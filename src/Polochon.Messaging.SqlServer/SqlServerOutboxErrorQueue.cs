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
    /// The error queue of a <see cref="SqlServerOutbox{TContext}"/> (see
    /// <see cref="SqlServerOutbox{TContext}.ErrorQueue"/>): a table of the same
    /// <typeparamref name="TContext"/>, mapped by <see cref="ModelBuilderExtensions.AddPolochonOutbox"/>,
    /// holding the outbox messages that could not be relayed, as they were stored, with the modules
    /// they were still owed to.
    /// </summary>
    /// <remarks>
    /// Both tables share the database, so a message moves between them in one transaction: when it
    /// is abandoned or dead-lettered, and when it is requeued (deleting it here and adding it back
    /// to the outbox). Two concurrent requeues of the same message put it back once.
    /// </remarks>
    /// <typeparam name="TContext">The module's EF Core context, which maps both tables.</typeparam>
    public sealed class SqlServerOutboxErrorQueue<TContext> : IOutboxErrorQueueMonitor
        where TContext : DbContext
    {
        /// <summary>How many rows <see cref="PurgeAsync"/> deletes per statement, so a purge never holds a long transaction.</summary>
        public const int PurgeBatchSize = 1000;

        private readonly IServiceScopeFactory scopeFactory;
        private readonly JsonSerializerOptions serializerOptions;
        private readonly ILogger logger;
        private readonly Action notifyRequeued;

        internal SqlServerOutboxErrorQueue(IServiceScopeFactory scopeFactory, JsonSerializerOptions serializerOptions, ILogger logger, Action notifyRequeued)
        {
            this.scopeFactory = scopeFactory;
            this.serializerOptions = serializerOptions;
            this.logger = logger;
            this.notifyRequeued = notifyRequeued;
        }

        /// <inheritdoc/>
        public QueueMonitorCapabilities Capabilities => QueueMonitorCapabilities.All;

        /// <inheritdoc/>
        public async ValueTask<long> CountAsync(CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);
            return await context.Set<OutboxErrorRecord>().LongCountAsync(cancellationToken);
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
            var rows = await context.Set<OutboxErrorRecord>().AsNoTracking()
                .Where(x => x.Sequence > after)
                .OrderBy(x => x.Sequence)
                .Take(pageSize + 1)
                .ToListAsync(cancellationToken);

            var next = rows.Count > pageSize ? rows[pageSize - 1].Sequence.ToString(CultureInfo.InvariantCulture) : null;
            var messages = rows.Take(pageSize)
                .Select(x => new MonitoredMessage(
                    x.Id.ToString(),
                    x.MessageType,
                    x.Payload,
                    x.Attempts,
                    new DateTimeOffset(DateTime.SpecifyKind(x.FailedAt, DateTimeKind.Utc)),
                    VisibleAt: null,
                    x.Error,
                    x.Destinations is null ? null : JsonSerializer.Deserialize<string[]>(x.Destinations)))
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
            return await context.Set<OutboxErrorRecord>().Where(x => x.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// In one transaction: the row is deleted here and added back to the outbox, as it was
        /// stored, with the same message id and its remaining destinations, and a fresh attempt
        /// count. A message whose type this process does not know, or whose JSON does not read back
        /// as that type, is <see cref="RequeueOutcome.Unreadable"/> and stays.
        /// </remarks>
        public async ValueTask<RequeueResult> RequeueAsync(string messageId, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            if (!Guid.TryParse(messageId, out var id))
            {
                return RequeueResult.NotFound;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);
            var result = await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                context.ChangeTracker.Clear();
                var row = await context.Set<OutboxErrorRecord>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (row is null)
                {
                    return RequeueResult.NotFound;
                }

                if (!IsReadable(row))
                {
                    return new RequeueResult(RequeueOutcome.Unreadable, $"Message '{messageId}' cannot be read back as an integration event of type '{row.MessageType}' by this process.");
                }

                _ = context.Remove(row);
                _ = context.Set<OutboxRecord>().Add(new OutboxRecord
                {
                    MessageId = row.MessageId,
                    MessageType = row.MessageType,
                    Payload = row.Payload,
                    Destinations = row.Destinations,
                });

                try
                {
                    // One SaveChanges, one transaction: deleting a row another requeue already
                    // deleted affects nothing, which fails it all - the message goes back once.
                    _ = await context.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    return RequeueResult.NotFound;
                }

                logger.LogInformation("Outbox message {MessageId} ({MessageType}) requeued from the outbox error queue for {Destinations}", row.MessageId, row.MessageType, row.Destinations ?? "every module handling it");
                return RequeueResult.Requeued;
            });

            if (result.Outcome == RequeueOutcome.Requeued)
            {
                notifyRequeued();
            }

            return result;
        }

        /// <inheritdoc/>
        /// <remarks>Deletes in batches of <see cref="PurgeBatchSize"/> rows, seeking them by failure time.</remarks>
        public async ValueTask<long> PurgeAsync(DateTimeOffset? failedBefore, CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);
            var rows = context.Set<OutboxErrorRecord>().AsQueryable();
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

            logger.LogInformation("{Count} messages purged from the outbox error queue (failed before {FailedBefore})", deleted, failedBefore);
            return deleted;
        }

        private static async Task<TContext> CreateContextAsync(AsyncServiceScope scope, CancellationToken cancellationToken)
        {
            var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContextAsync(cancellationToken);
            try
            {
                OutboxSql.EnsureMapped(context);
            }
            catch
            {
                await context.DisposeAsync();
                throw;
            }

            return context;
        }

        private bool IsReadable(OutboxErrorRecord row)
        {
            try
            {
                var type = Type.GetType(row.MessageType, throwOnError: false);
                return type is not null
                    && !type.IsAbstract
                    && typeof(IIntegrationEvent).IsAssignableFrom(type)
                    && JsonSerializer.Deserialize(row.Payload, type, serializerOptions) is IIntegrationEvent;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException or IOException or BadImageFormatException)
            {
                return false;
            }
        }
    }
}
