using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Durable <see cref="IPoisonQueue"/> stored in a table of the module's own
    /// <typeparamref name="TContext"/> (see <see cref="ModelBuilderExtensions.AddPolochonPoisonQueue"/>):
    /// one row per invalid or abandoned message, with its content, the reason and where it came
    /// from, kept until deleted from its monitor (<see cref="IPoisonQueueMonitor"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// No longer registered on its own (since 0.9.1): an inbox and its poison queue are a pair of the
    /// same technology, and this package has no inbox yet. Create one directly to drain the rows an
    /// earlier version wrote: read them with <see cref="PeekAsync"/>, then
    /// <see cref="RequeueAsync"/> each into the module's inbox, or delete them.
    /// </para>
    /// Each message is written in a transaction of its own, and the write throws if it fails: the
    /// caller then keeps the message where it was.
    /// </remarks>
    /// <typeparam name="TContext">The module's EF Core context, which maps the poison queue table.</typeparam>
    public sealed class SqlServerPoisonQueue<TContext> : IPoisonQueue, IPoisonQueueMonitor
        where TContext : DbContext
    {
        private readonly IServiceScopeFactory scopeFactory;
        private readonly ILogger<SqlServerPoisonQueue<TContext>> logger;
        private readonly JsonSerializerOptions serializerOptions;

        /// <summary>
        /// Initializes a new instance of the <see cref="SqlServerPoisonQueue{TContext}"/> class.
        /// </summary>
        /// <param name="scopeFactory">Creates the DI scope each database operation resolves its <see cref="IDbContextFactory{TContext}"/> from.</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline.</param>
        /// <param name="serializerOptions">How integration events are serialized into the table, or <c>null</c> for <see cref="JsonSerializerDefaults.General"/>.</param>
        /// <exception cref="ArgumentNullException">A required argument is <c>null</c>.</exception>
        public SqlServerPoisonQueue(IServiceScopeFactory scopeFactory, ILogger<SqlServerPoisonQueue<TContext>> logger, JsonSerializerOptions? serializerOptions = null)
        {
            ArgumentNullException.ThrowIfNull(scopeFactory);
            ArgumentNullException.ThrowIfNull(logger);

            this.scopeFactory = scopeFactory;
            this.logger = logger;
            this.serializerOptions = serializerOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.General);
        }

        /// <summary>How many rows <see cref="PurgeAsync"/> deletes per statement, so a purge never holds a long transaction.</summary>
        public const int PurgeBatchSize = 1000;

        /// <inheritdoc/>
        public QueueMonitorCapabilities Capabilities => QueueMonitorCapabilities.All;

        /// <inheritdoc/>
        /// <exception cref="Exception">The row could not be written.</exception>
        public async ValueTask PublishFailedMessageAsync(IIntegrationEvent message, Exception exception, CancellationToken cancellationToken)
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
                new PoisonRecord
                {
                    MessageType = Truncate(JsonRoundTrip.TypeName(message.GetType()), ModelBuilderExtensions.MaxMessageTypeLength),
                    Content = content,
                    Error = exception.ToString(),
                    SourceMessageId = message.Id.ToString(),
                    Attempt = 1,
                },
                cancellationToken);

            logger.LogError(exception, "Message {MessageType} ({MessageId}) moved to the poison queue", message.GetType(), message.Id);
        }

        /// <inheritdoc/>
        /// <exception cref="Exception">The row could not be written.</exception>
        public async ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(exception);

            await AddAsync(
                new PoisonRecord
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

            return await context.Set<PoisonRecord>().LongCountAsync(cancellationToken);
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

            var rows = await context.Set<PoisonRecord>().AsNoTracking()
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

            return await context.Set<PoisonRecord>().Where(x => x.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The event is rebuilt from the row's type name and content with this poison queue's
        /// serializer options: a row whose type this process does not know, or whose content does
        /// not read back as that type (e.g. an unreadable outbox row), is
        /// <see cref="RequeueOutcome.Unreadable"/> and stays.
        /// </remarks>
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
                var row = await context.Set<PoisonRecord>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (row is null)
                {
                    return RequeueResult.NotFound;
                }

                if (Rebuild(row) is not { } message)
                {
                    return new RequeueResult(RequeueOutcome.Unreadable, $"Message '{messageId}' cannot be read back as an integration event of type '{row.MessageType}' by this process.");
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
        /// <remarks>Deletes in batches of <see cref="PurgeBatchSize"/> rows, seeking them by failure time.</remarks>
        public async ValueTask<long> PurgeAsync(DateTimeOffset? failedBefore, CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            var rows = context.Set<PoisonRecord>().AsQueryable();
            if (failedBefore is { } before)
            {
                var utc = before.UtcDateTime;
                rows = rows.Where(x => x.FailedAt < utc);
            }

            long deleted = 0;
            int batch;
            do
            {
                batch = await rows.Take(PurgeBatchSize).ExecuteDeleteAsync(cancellationToken);
                deleted += batch;
            }
            while (batch == PurgeBatchSize);

            logger.LogInformation("{Count} messages purged from the poison queue (failed before {FailedBefore})", deleted, failedBefore);
            return deleted;
        }

        private IIntegrationEvent? Rebuild(PoisonRecord row)
        {
            var type = Type.GetType(row.MessageType, throwOnError: false);
            if (type is null || type.IsAbstract || !typeof(IIntegrationEvent).IsAssignableFrom(type) || string.IsNullOrEmpty(row.Content))
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize(row.Content, type, serializerOptions) as IIntegrationEvent;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
            {
                return null;
            }
        }

        private static async Task<TContext> CreateContextAsync(AsyncServiceScope scope, CancellationToken cancellationToken)
        {
            var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContextAsync(cancellationToken);
            if (context.Model.FindEntityType(typeof(PoisonRecord)) is null)
            {
                await context.DisposeAsync();
                throw new InvalidOperationException($"The poison queue table is not mapped in {typeof(TContext).Name}: call modelBuilder.AddPolochonPoisonQueue() in its OnModelCreating, then add a migration.");
            }

            return context;
        }

        private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

        private async Task AddAsync(PoisonRecord record, CancellationToken cancellationToken)
        {
            record.Id = Guid.CreateVersion7();

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            _ = context.Set<PoisonRecord>().Add(record);
            _ = await context.SaveChangesAsync(cancellationToken);
        }
    }
}
