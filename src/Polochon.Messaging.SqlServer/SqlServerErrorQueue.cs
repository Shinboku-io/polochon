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
    /// Durable <see cref="IErrorQueue"/> stored in a table of the module's own
    /// <typeparamref name="TContext"/> (see <see cref="ModelBuilderExtensions.AddPolochonErrorQueue"/>):
    /// one row per invalid or abandoned message, with its content, the reason and where it came
    /// from, kept until deleted from its monitor (<see cref="IErrorQueueMonitor"/>).
    /// </summary>
    /// <remarks>
    /// Each message is written in a transaction of its own, and the write throws if it fails: the
    /// caller then keeps the message where it was.
    /// </remarks>
    /// <typeparam name="TContext">The module's EF Core context, which maps the error queue table.</typeparam>
    public sealed class SqlServerErrorQueue<TContext> : IErrorQueue, IErrorQueueMonitor
        where TContext : DbContext
    {
        private readonly IServiceScopeFactory scopeFactory;
        private readonly ILogger<SqlServerErrorQueue<TContext>> logger;
        private readonly JsonSerializerOptions serializerOptions;

        /// <summary>
        /// Initializes a new instance of the <see cref="SqlServerErrorQueue{TContext}"/> class.
        /// </summary>
        /// <param name="scopeFactory">Creates the DI scope each database operation resolves its <see cref="IDbContextFactory{TContext}"/> from.</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline.</param>
        /// <param name="serializerOptions">How integration events are serialized into the table, or <c>null</c> for <see cref="JsonSerializerDefaults.General"/>.</param>
        /// <exception cref="ArgumentNullException">A required argument is <c>null</c>.</exception>
        public SqlServerErrorQueue(IServiceScopeFactory scopeFactory, ILogger<SqlServerErrorQueue<TContext>> logger, JsonSerializerOptions? serializerOptions = null)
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
                new ErrorRecord
                {
                    MessageType = Truncate(JsonRoundTrip.TypeName(message.GetType()), ModelBuilderExtensions.MaxMessageTypeLength),
                    Content = content,
                    Error = exception.ToString(),
                    SourceMessageId = message.Id.ToString(),
                    Attempt = 1,
                },
                cancellationToken);

            logger.LogError(exception, "Message {MessageType} ({MessageId}) moved to the error queue", message.GetType(), message.Id);
        }

        /// <inheritdoc/>
        /// <exception cref="Exception">The row could not be written.</exception>
        public async ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(exception);

            await AddAsync(
                new ErrorRecord
                {
                    MessageType = Truncate(message.MessageType, ModelBuilderExtensions.MaxMessageTypeLength),
                    Content = message.Content,
                    Error = exception.ToString(),
                    Source = Truncate(message.Source, ModelBuilderExtensions.MaxSourceLength),
                    SourceMessageId = message.MessageId is null ? null : Truncate(message.MessageId, ModelBuilderExtensions.MaxSourceLength),
                    Attempt = message.Attempt,
                },
                cancellationToken);

            logger.LogError(exception, "Unreadable message {MessageId} ({MessageType}) from {Source} moved to the error queue", message.MessageId, message.MessageType, message.Source);
        }

        /// <inheritdoc/>
        public async ValueTask<long> CountAsync(CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            return await context.Set<ErrorRecord>().LongCountAsync(cancellationToken);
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

            var rows = await context.Set<ErrorRecord>().AsNoTracking()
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

            return await context.Set<ErrorRecord>().Where(x => x.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The event is rebuilt from the row's type name and content with this error queue's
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

            ErrorRecord? row;
            await using (var scope = scopeFactory.CreateAsyncScope())
            await using (var context = await CreateContextAsync(scope, cancellationToken))
            {
                row = await context.Set<ErrorRecord>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
            }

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

            await inbox.PublishMessageAsync(message, cancellationToken);
            _ = await DeleteAsync(messageId, cancellationToken);
            logger.LogInformation("Message {MessageId} ({MessageType}) requeued from the error queue", messageId, row.MessageType);

            return RequeueResult.Requeued;
        }

        /// <inheritdoc/>
        /// <remarks>Deletes in batches of <see cref="PurgeBatchSize"/> rows, seeking them by failure time.</remarks>
        public async ValueTask<long> PurgeAsync(DateTimeOffset? failedBefore, CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            var rows = context.Set<ErrorRecord>().AsQueryable();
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

            logger.LogInformation("{Count} messages purged from the error queue (failed before {FailedBefore})", deleted, failedBefore);
            return deleted;
        }

        private IIntegrationEvent? Rebuild(ErrorRecord row)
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
            if (context.Model.FindEntityType(typeof(ErrorRecord)) is null)
            {
                await context.DisposeAsync();
                throw new InvalidOperationException($"The error queue table is not mapped in {typeof(TContext).Name}: call modelBuilder.AddPolochonErrorQueue() in its OnModelCreating, then add a migration.");
            }

            return context;
        }

        private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

        private async Task AddAsync(ErrorRecord record, CancellationToken cancellationToken)
        {
            record.Id = Guid.CreateVersion7();

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            _ = context.Set<ErrorRecord>().Add(record);
            _ = await context.SaveChangesAsync(cancellationToken);
        }
    }
}
