using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Durable <see cref="IPoisonQueue"/> stored in a table of the module's own
    /// <typeparamref name="TContext"/>, mapped with the inbox table by
    /// <see cref="ModelBuilderExtensions.AddPolochonInbox"/>: one row per invalid, unreadable or
    /// abandoned message, with its content, the reason and where it came from, kept until deleted,
    /// requeued or purged from its monitor (<see cref="IPoisonQueueMonitor"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The poison queue of a <see cref="SqlServerInbox{TContext}"/>: <c>WithSqlServerInbox</c> registers
    /// both, as a pair. The inbox moves its own messages here itself, each in one statement with its
    /// removal from the inbox table; <see cref="PublishFailedMessageAsync"/> and
    /// <see cref="PublishUnreadableMessageAsync"/> write a row each, in a transaction of its own, and
    /// throw if it fails: the caller then keeps the message where it was. <see cref="RequeueAsync"/> puts
    /// a row back into the module's inbox.
    /// </para>
    /// <para>
    /// It can also be created directly over a table mapped alone (<see cref="ModelBuilderExtensions.AddPolochonPoisonQueue"/>),
    /// e.g. to drain the rows a SQL Server poison queue wrote up to 0.9.0 next to an inbox of another
    /// technology: read them with <see cref="PeekAsync"/>, then <see cref="RequeueAsync"/> each into the
    /// module's inbox, or delete them.
    /// </para>
    /// </remarks>
    /// <typeparam name="TContext">The module's EF Core context, which maps the poison queue table.</typeparam>
    public sealed class SqlServerPoisonQueue<TContext> : IPoisonQueue, IPoisonQueueMonitor
        where TContext : DbContext
    {
        private readonly SqlServerPoisonQueueCore<TContext, PoisonRecord> core;

        /// <summary>
        /// Initializes a new instance of the <see cref="SqlServerPoisonQueue{TContext}"/> class.
        /// </summary>
        /// <param name="scopeFactory">Creates the DI scope each database operation resolves its <see cref="IDbContextFactory{TContext}"/> from.</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline.</param>
        /// <param name="serializerOptions">How messages are serialized into the table, or <c>null</c> for <see cref="JsonSerializerDefaults.General"/>: the inbox's (<see cref="SqlServerInboxOptions.SerializerOptions"/>).</param>
        /// <exception cref="ArgumentNullException">A required argument is <c>null</c>.</exception>
        public SqlServerPoisonQueue(IServiceScopeFactory scopeFactory, ILogger<SqlServerPoisonQueue<TContext>> logger, JsonSerializerOptions? serializerOptions = null)
        {
            ArgumentNullException.ThrowIfNull(scopeFactory);
            ArgumentNullException.ThrowIfNull(logger);

            core = new(scopeFactory, logger, serializerOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.General), nameof(ModelBuilderExtensions.AddPolochonInbox));
        }

        /// <summary>How many rows <see cref="PurgeAsync"/> deletes per statement, so a purge never holds a long transaction.</summary>
        public const int PurgeBatchSize = 1000;

        /// <inheritdoc/>
        public QueueMonitorCapabilities Capabilities => QueueMonitorCapabilities.All;

        /// <inheritdoc/>
        /// <exception cref="Exception">The row could not be written.</exception>
        public ValueTask PublishFailedMessageAsync(IQueuedMessage message, Exception exception, CancellationToken cancellationToken)
            => core.PublishFailedMessageAsync(message, exception, cancellationToken);

        /// <inheritdoc/>
        /// <exception cref="Exception">The row could not be written.</exception>
        public ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
            => core.PublishUnreadableMessageAsync(message, exception, cancellationToken);

        /// <inheritdoc/>
        public ValueTask<long> CountAsync(CancellationToken cancellationToken) => core.CountAsync(cancellationToken);

        /// <inheritdoc/>
        public ValueTask<MessagePage> PeekAsync(string? cursor, int pageSize, CancellationToken cancellationToken)
            => core.PeekAsync(cursor, pageSize, cancellationToken);

        /// <inheritdoc/>
        public ValueTask<bool> DeleteAsync(string messageId, CancellationToken cancellationToken) => core.DeleteAsync(messageId, cancellationToken);

        /// <inheritdoc/>
        /// <remarks>
        /// The event is rebuilt from the row's type name and content with this poison queue's
        /// serializer options: a row whose type this process does not know, or whose content does
        /// not read back as that type (e.g. an unreadable inbox row), is
        /// <see cref="RequeueOutcome.Unreadable"/> and stays. The row is deleted in a transaction kept
        /// open while the event is written to <paramref name="inbox"/>: two concurrent requeues of
        /// the same row write it once.
        /// </remarks>
        public ValueTask<RequeueResult> RequeueAsync(string messageId, IInboxWriter inbox, CancellationToken cancellationToken)
            => core.RequeueAsync(messageId, inbox, cancellationToken);

        /// <inheritdoc/>
        /// <remarks>Deletes in batches of <see cref="PurgeBatchSize"/> rows, seeking them by failure time.</remarks>
        public ValueTask<long> PurgeAsync(DateTimeOffset? failedBefore, CancellationToken cancellationToken)
            => core.PurgeAsync(failedBefore, cancellationToken);
    }

    /// <summary>
    /// The implementation of a SQL Server poison queue over the table of <typeparamref name="TRecord"/>:
    /// shared by every poison table, each with its own record type.
    /// </summary>
    /// <typeparam name="TContext">The module's EF Core context, which maps the table.</typeparam>
    /// <typeparam name="TRecord">The table's record type.</typeparam>
    internal sealed class SqlServerPoisonQueueCore<TContext, TRecord> : IPoisonQueue, IPoisonQueueMonitor
        where TContext : DbContext
        where TRecord : PoisonRecordBase, new()
    {
        private readonly IServiceScopeFactory scopeFactory;
        private readonly ILogger logger;
        private readonly JsonSerializerOptions serializerOptions;
        private readonly string mappingCall;

        public SqlServerPoisonQueueCore(IServiceScopeFactory scopeFactory, ILogger logger, JsonSerializerOptions serializerOptions, string mappingCall)
        {
            this.scopeFactory = scopeFactory;
            this.logger = logger;
            this.serializerOptions = serializerOptions;
            this.mappingCall = mappingCall;
        }

        public QueueMonitorCapabilities Capabilities => QueueMonitorCapabilities.All;

        /// <inheritdoc/>
        public async ValueTask PublishFailedMessageAsync(IQueuedMessage message, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(exception);

            string content;
            try
            {
                content = JsonSerializer.Serialize(message, message.GetType(), serializerOptions);
            }
            catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
            {
                // Keep what can be kept: the type and the reason.
                content = string.Empty;
            }

            await AddAsync(
                new TRecord
                {
                    MessageType = Truncate(JsonRoundTrip.TypeName(message.GetType()), ModelBuilderExtensions.MaxMessageTypeLength),
                    Content = content,
                    Error = exception.ToString(),
                    SourceMessageId = (message as INotification)?.Id.ToString(),
                    Attempt = 1,
                },
                cancellationToken);

            logger.LogError(exception, "Message {MessageType} ({MessageId}) moved to the poison queue", message.GetType(), (message as INotification)?.Id);
        }

        /// <inheritdoc/>
        public async ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(exception);

            await AddAsync(
                new TRecord
                {
                    MessageType = Truncate(message.MessageType, ModelBuilderExtensions.MaxMessageTypeLength),
                    Content = message.Content,
                    Error = exception.ToString(),
                    Source = Truncate(message.Source, ModelBuilderExtensions.MaxSourceLength),
                    SourceMessageId = message.MessageId is null ? null : Truncate(message.MessageId, ModelBuilderExtensions.MaxSourceLength),
                    Attempt = message.Attempt,
                },
                cancellationToken);

            logger.LogError(exception, "Unreadable message {MessageId} ({MessageType}) from {Source} moved to the poison queue", message.MessageId, message.MessageType, message.Source);
        }

        /// <inheritdoc/>
        public async ValueTask<long> CountAsync(CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            return await context.Set<TRecord>().LongCountAsync(cancellationToken);
        }

        /// <inheritdoc/>
        public async ValueTask<MessagePage> PeekAsync(string? cursor, int pageSize, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

            long after = 0;
            if (cursor is not null && !long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out after))
            {
                throw new ArgumentException("The cursor was not returned by this monitor.", nameof(cursor));
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            var rows = await context.Set<TRecord>().AsNoTracking()
                .Where(x => x.Sequence > after)
                .OrderBy(x => x.Sequence)
                .Take(pageSize + 1)
                .ToListAsync(cancellationToken);

            var next = rows.Count > pageSize ? rows[pageSize - 1].Sequence.ToString(CultureInfo.InvariantCulture) : null;
            var messages = rows.Take(pageSize)
                .Select(x => new MonitoredMessage(
                    x.Id.ToString(),
                    x.MessageType,
                    x.Content,
                    x.Attempt,
                    new DateTimeOffset(DateTime.SpecifyKind(x.FailedAt, DateTimeKind.Utc)),
                    VisibleAt: null,
                    x.Error,
                    Destinations: null))
                .ToList();

            return new MessagePage(messages, next);
        }

        /// <inheritdoc/>
        public async ValueTask<bool> DeleteAsync(string messageId, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

            if (!Guid.TryParse(messageId, out var id))
            {
                return false;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            return await context.Set<TRecord>().Where(x => x.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;
        }

        /// <inheritdoc/>
        public async ValueTask<RequeueResult> RequeueAsync(string messageId, IInboxWriter inbox, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            ArgumentNullException.ThrowIfNull(inbox);

            if (!Guid.TryParse(messageId, out var id))
            {
                return RequeueResult.NotFound;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);
            return await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                context.ChangeTracker.Clear();
                await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                var row = await context.Set<TRecord>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (row is null)
                {
                    return RequeueResult.NotFound;
                }

                if (Rebuild(row) is not { } message)
                {
                    return new RequeueResult(RequeueOutcome.Unreadable, $"Message '{messageId}' cannot be read back as a queued message of type '{row.MessageType}' by this process.");
                }

                var validation = inbox.Validate(message);
                if (!validation.IsValid)
                {
                    return new RequeueResult(RequeueOutcome.RejectedByInbox, validation.Reason);
                }

                // Deleted first, in a transaction kept open while the event is written: a concurrent
                // requeue waits for it, then deletes nothing and stops - the event is written once.
                // If writing fails, the transaction is rolled back and the row stays.
                _ = context.Remove(row);
                try
                {
                    _ = await context.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    return RequeueResult.NotFound;
                }

                await inbox.PublishMessageAsync(message, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                logger.LogInformation("Message {MessageId} ({MessageType}) requeued from the poison queue", messageId, row.MessageType);
                return RequeueResult.Requeued;
            });
        }

        /// <inheritdoc/>
        public async ValueTask<long> PurgeAsync(DateTimeOffset? failedBefore, CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            var rows = context.Set<TRecord>().AsQueryable();
            if (failedBefore is { } before)
            {
                var utc = before.UtcDateTime;
                rows = rows.Where(x => x.FailedAt < utc);
            }

            long deleted = 0;
            int batch;
            do
            {
                batch = await rows.Take(SqlServerPoisonQueue<TContext>.PurgeBatchSize).ExecuteDeleteAsync(cancellationToken);
                deleted += batch;
            }
            while (batch == SqlServerPoisonQueue<TContext>.PurgeBatchSize);

            logger.LogInformation("{Count} messages purged from the poison queue (failed before {FailedBefore})", deleted, failedBefore);
            return deleted;
        }

        private IQueuedMessage? Rebuild(TRecord row)
        {
            var type = Type.GetType(row.MessageType, throwOnError: false);
            if (type is null || type.IsAbstract || !typeof(IQueuedMessage).IsAssignableFrom(type) || string.IsNullOrEmpty(row.Content))
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize(row.Content, type, serializerOptions) as IQueuedMessage;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
            {
                return null;
            }
        }

        private async Task<TContext> CreateContextAsync(AsyncServiceScope scope, CancellationToken cancellationToken)
        {
            var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContextAsync(cancellationToken);
            if (context.Model.FindEntityType(typeof(TRecord)) is null)
            {
                await context.DisposeAsync();
                throw new InvalidOperationException($"The poison queue table is not mapped in {typeof(TContext).Name}: call modelBuilder.{mappingCall}() in its OnModelCreating, then add a migration.");
            }

            return context;
        }

        private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

        private async Task AddAsync(TRecord record, CancellationToken cancellationToken)
        {
            record.Id = Guid.CreateVersion7();

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            _ = context.Set<TRecord>().Add(record);
            _ = await context.SaveChangesAsync(cancellationToken);
        }
    }
}
