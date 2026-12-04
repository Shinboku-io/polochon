using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Persistence;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Durable, transactional <see cref="IOutbox"/> stored in a table of the module's own
    /// <typeparamref name="TContext"/> (see <see cref="ModelBuilderExtensions.AddPolochonOutbox"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Writing.</b> A <see cref="UnitOfWork{TContext}"/> checks each integration event with
    /// <see cref="Validate"/> (it must come back unchanged after a round trip through JSON), then
    /// adds it to the table in the same <c>SaveChanges</c> as the data that raised it (see
    /// <see cref="ITransactionalOutboxWriter"/>): either both are saved or neither is.
    /// </para>
    /// <para>
    /// <b>Reading.</b> <see cref="ReadPendingMessagesAsync"/> leases rows readable now: their
    /// readable-from date (<c>LockedUntil</c>) moves to the end of the lease, so other readers, in
    /// any process, skip them. <see cref="CompleteAsync"/> marks a row processed;
    /// <see cref="RetryLaterAsync"/> makes it readable again after a delay, for its remaining
    /// destinations only. A lease only runs out when its reader dies, and the row is then read
    /// again: delivery is at least once. Every date comes from the database clock.
    /// </para>
    /// <para>
    /// <b>Never dropped.</b> A row is only marked processed once delivered, abandoned from the
    /// monitor, or found unreadable (invalid JSON, or a type that is not an integration event), the
    /// last two after it is written to the module's <see cref="IErrorQueue"/>. A row whose type this
    /// process does not know - e.g. written by a newer version - waits
    /// <see cref="SqlServerOutboxOptions.UnknownTypeRetryDelay"/> and is read again.
    /// </para>
    /// <para>
    /// <b>Cost when idle.</b> The table is read on a relay pass only when this process committed a
    /// message since the last read, or <see cref="SqlServerOutboxOptions.IdlePollInterval"/> has
    /// passed. Processed rows older than <see cref="SqlServerOutboxOptions.Retention"/> are deleted
    /// during those reads, at most every <see cref="SqlServerOutboxOptions.CleanupInterval"/>.
    /// </para>
    /// </remarks>
    /// <typeparam name="TContext">The module's EF Core context, which maps the outbox table.</typeparam>
    public sealed class SqlServerOutbox<TContext> : IOutbox, ITransactionalOutboxWriter, IOutboxMonitor
        where TContext : DbContext
    {
        private readonly IServiceScopeFactory scopeFactory;
        private readonly SqlServerOutboxOptions options;
        private readonly IErrorQueue errorQueue;
        private readonly ILogger<SqlServerOutbox<TContext>> logger;
        private readonly TimeProvider timeProvider;
        private readonly JsonSerializerOptions serializerOptions;

        // 1 when this process may have committed messages since the table was last read. Starts
        // at 1 so the first pass picks up whatever earlier processes left behind.
        private int pendingHint = 1;
        private long lastPollTimestamp;
        private long lastCleanupTimestamp;
        private int cleanedOnce;

        /// <summary>
        /// Initializes a new instance of the <see cref="SqlServerOutbox{TContext}"/> class.
        /// </summary>
        /// <param name="scopeFactory">Creates the DI scope each database operation resolves its <see cref="IDbContextFactory{TContext}"/> from.</param>
        /// <param name="options">Leases, retention, delays and read frequency.</param>
        /// <param name="errorQueue">Where a row that cannot be read back, or abandoned from the monitor, is written.</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline.</param>
        /// <param name="timeProvider">Clock used to pace reads and cleanups in this process; leases use the database clock. Defaults to <see cref="TimeProvider.System"/>.</param>
        /// <exception cref="ArgumentNullException">A required argument is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="SqlServerOutboxOptions"/>.</exception>
        public SqlServerOutbox(
            IServiceScopeFactory scopeFactory,
            SqlServerOutboxOptions options,
            IErrorQueue errorQueue,
            ILogger<SqlServerOutbox<TContext>> logger,
            TimeProvider? timeProvider = null)
        {
            ArgumentNullException.ThrowIfNull(scopeFactory);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(errorQueue);
            ArgumentNullException.ThrowIfNull(logger);
            options.Validate();

            this.scopeFactory = scopeFactory;
            this.options = options;
            this.errorQueue = errorQueue;
            this.logger = logger;
            this.timeProvider = timeProvider ?? TimeProvider.System;
            serializerOptions = options.SerializerOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.General);
        }

        /// <inheritdoc/>
        public QueueMonitorCapabilities Capabilities => QueueMonitorCapabilities.All;

        /// <inheritdoc/>
        /// <remarks>
        /// Valid when the event's type name fits the table and resolves back to its type, and its
        /// JSON is the same after being read back and serialized again (see <see cref="JsonRoundTrip"/>).
        /// </remarks>
        public MessageValidation Validate(IIntegrationEvent message)
        {
            ArgumentNullException.ThrowIfNull(message);

            var typeName = JsonRoundTrip.TypeName(message.GetType());
            if (typeName.Length > ModelBuilderExtensions.MaxMessageTypeLength)
            {
                return MessageValidation.Invalid($"its type name is longer than the {ModelBuilderExtensions.MaxMessageTypeLength} characters the outbox can store.");
            }

            return JsonRoundTrip.Check(message, serializerOptions, options.IncludePayloadInValidationErrors);
        }

        /// <inheritdoc/>
        /// <exception cref="InvalidOperationException"><paramref name="context"/> is not a <typeparamref name="TContext"/>, or its model does not map the outbox table.</exception>
        public void AddToContext(DbContext context, IReadOnlyCollection<IIntegrationEvent> messages)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(messages);

            if (context is not TContext)
            {
                // The relay only reads TContext's table: rows added to another context's table
                // would be committed and then never delivered.
                throw new InvalidOperationException(
                    $"This module's outbox is stored in {typeof(TContext).Name}, but the unit of work committing these integration events uses {context.GetType().Name}.");
            }

            OutboxSql.EnsureMapped(context);

            var records = context.Set<OutboxRecord>();
            foreach (var message in messages)
            {
                _ = records.Add(CreateRecord(message));
            }
        }

        /// <inheritdoc/>
        public void NotifyCommitted() => Volatile.Write(ref pendingHint, 1);

        /// <summary>
        /// Stores <paramref name="message"/> in the outbox table right away, in a transaction of
        /// its own, once <see cref="Validate"/> accepts it. Prefer raising the event on an aggregate
        /// committed through a <see cref="UnitOfWork{TContext}"/>: only then is it saved atomically
        /// with the change that raised it.
        /// </summary>
        /// <param name="message">The integration event to store.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the event is stored.</returns>
        /// <exception cref="InvalidIntegrationEventException">The outbox cannot store the event.</exception>
        public async ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);

            var validation = Validate(message);
            if (!validation.IsValid)
            {
                throw new InvalidIntegrationEventException(message, validation);
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);
            OutboxSql.EnsureMapped(context);

            _ = context.Set<OutboxRecord>().Add(CreateRecord(message));
            _ = await context.SaveChangesAsync(cancellationToken);

            NotifyCommitted();
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Leases rows in batches of <see cref="SqlServerOutboxOptions.ClaimBatchSize"/>, only
        /// those already pending when the pass reached them: a row given back during the pass
        /// waits for the next one. Leases still held when the enumeration ends - messages never
        /// handed out, or handed out but never settled - are given back at once.
        /// </remarks>
        public async IAsyncEnumerable<OutboxMessage> ReadPendingMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (!ShouldPoll())
            {
                yield break;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);
            var sql = OutboxSql.For(context);

            await CleanupIfDueAsync(context, sql, cancellationToken);

            var outstanding = new List<SqlServerOutboxMessage>();
            try
            {
                long after = 0;
                while (!cancellationToken.IsCancellationRequested)
                {
                    _ = outstanding.RemoveAll(x => x.Settled);

                    var leaseId = Guid.NewGuid();
                    var rows = await ClaimAsync(context, sql, leaseId, after, cancellationToken);
                    if (rows.Count == 0)
                    {
                        break;
                    }

                    after = rows[^1].Sequence;

                    foreach (var row in rows)
                    {
                        var message = await ToMessageAsync(context, sql, row, leaseId);
                        if (message is not null)
                        {
                            outstanding.Add(message);
                        }
                    }

                    foreach (var message in outstanding.Where(x => !x.Yielded).ToList())
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            yield break;
                        }

                        message.Yielded = true;
                        yield return message;
                    }

                    if (rows.Count < options.ClaimBatchSize)
                    {
                        break;
                    }
                }
            }
            finally
            {
                await ReleaseOutstandingAsync(context, sql, outstanding);
            }
        }

        /// <inheritdoc/>
        /// <exception cref="ArgumentException"><paramref name="message"/> was not read from this outbox.</exception>
        public async ValueTask CompleteAsync(OutboxMessage message, CancellationToken cancellationToken)
        {
            var leased = Own(message);

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            await MarkProcessedAsync(context, OutboxSql.For(context), leased.Sequence, leased.LeaseId, leased.MessageId, error: null, cancellationToken);
            leased.Settled = true;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The delay is rounded up to whole seconds, on the database clock. The row keeps its
        /// position (rows are read in sequence order among those readable), and a pass never reads
        /// it twice.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="message"/> was not read from this outbox.</exception>
        /// <exception cref="InvalidOperationException">The destinations do not fit the table.</exception>
        public async ValueTask RetryLaterAsync(OutboxMessage message, TimeSpan delay, IReadOnlyCollection<string> remainingDestinations, CancellationToken cancellationToken)
        {
            var leased = Own(message);
            ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
            ArgumentNullException.ThrowIfNull(remainingDestinations);

            var destinations = JsonSerializer.Serialize(remainingDestinations);
            if (destinations.Length > ModelBuilderExtensions.MaxDestinationsLength)
            {
                throw new InvalidOperationException($"The remaining destinations of outbox message '{leased.MessageId}' do not fit the {ModelBuilderExtensions.MaxDestinationsLength} characters the outbox can store.");
            }

            logger.LogInformation(
                "Outbox message {MessageId} ({MessageType}) retried in {RetryDelay} for {Destinations} (attempt {Attempt})",
                leased.MessageId,
                leased.Message.GetType(),
                delay,
                remainingDestinations,
                leased.Attempt);

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            _ = await ReleaseAsync(context, OutboxSql.For(context), leased.Sequence, leased.LeaseId, error: null, undo: 0, delay, destinations, cancellationToken);
            leased.Settled = true;
        }

        /// <inheritdoc/>
        public async ValueTask<long> CountAsync(CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            return await context.Set<OutboxRecord>().LongCountAsync(x => x.ProcessedAt == null, cancellationToken);
        }

        /// <inheritdoc/>
        /// <remarks>One query over the pending rows, covered by the claim index; dates come from the database clock.</remarks>
        public async ValueTask<QueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            var row = (await context.Database.SqlQueryRaw<StatisticsRow>(OutboxSql.For(context).Statistics).ToListAsync(cancellationToken)).Single();

            return new QueueStatistics(
                row.Count,
                IsExactCount: true,
                row.OldestCreatedAt is { } oldest ? new DateTimeOffset(DateTime.SpecifyKind(oldest, DateTimeKind.Utc)) : null,
                row.Waiting,
                row.MaxAttempt);
        }

        /// <inheritdoc/>
        public async ValueTask<MessagePage> PeekAsync(string? cursor, int pageSize, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
            var after = ParseCursor(cursor);

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            var rows = await context.Set<OutboxRecord>().AsNoTracking()
                .Where(x => x.ProcessedAt == null && x.Sequence > after)
                .OrderBy(x => x.Sequence)
                .Take(pageSize + 1)
                .ToListAsync(cancellationToken);

            var next = rows.Count > pageSize ? rows[pageSize - 1].Sequence.ToString(CultureInfo.InvariantCulture) : null;
            var now = DateTime.UtcNow;
            var messages = rows.Take(pageSize)
                .Select(x => new MonitoredMessage(
                    x.MessageId.ToString(),
                    x.MessageType,
                    x.Payload,
                    x.Attempts,
                    new DateTimeOffset(DateTime.SpecifyKind(x.CreatedAt, DateTimeKind.Utc)),
                    x.LockedUntil is { } until && until > now ? new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc)) : null,
                    x.LastError,
                    ParseDestinations(x.Destinations)))
                .ToList();

            return new MessagePage(messages, next);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The message is written to the error queue - as an integration event, or as an
        /// unreadable message when it cannot be read back - then its row is marked processed with
        /// the reason, and deleted with the other processed rows after <see cref="SqlServerOutboxOptions.Retention"/>.
        /// </remarks>
        public async ValueTask<bool> AbandonAsync(string messageId, string reason, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);

            if (!Guid.TryParse(messageId, out var id))
            {
                return false;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            var row = await context.Set<OutboxRecord>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.MessageId == id && x.ProcessedAt == null, cancellationToken);
            if (row is null)
            {
                return false;
            }

            var abandoned = new InvalidOperationException($"Abandoned from the outbox monitor: {reason}");
            var message = TryDeserialize(row.MessageType, row.Payload);

            // Written to the error queue first: if that fails, the row stays pending.
            if (message is not null)
            {
                await errorQueue.PublishFailedMessageAsync(message, abandoned, cancellationToken);
            }
            else
            {
                await errorQueue.PublishUnreadableMessageAsync(Unreadable(context, row.MessageId, row.MessageType, row.Payload, row.Attempts), abandoned, cancellationToken);
            }

            var affected = await context.Database.ExecuteSqlRawAsync(
                OutboxSql.For(context).Abandon,
                [
                    new SqlParameter("@messageId", SqlDbType.UniqueIdentifier) { Value = id },
                    ErrorParameter(Describe(abandoned)),
                ],
                cancellationToken);

            return affected > 0;
        }

        private static async Task<TContext> CreateContextAsync(AsyncServiceScope scope, CancellationToken cancellationToken)
            => await scope.ServiceProvider.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContextAsync(cancellationToken);

        private static Task<List<ClaimedRow>> ClaimAsync(TContext context, OutboxSql sql, Guid leaseId, long after, int batchSize, int leaseSeconds, CancellationToken cancellationToken)
            => context.Database
                .SqlQueryRaw<ClaimedRow>(
                    sql.Claim,
                    new SqlParameter("@batch", SqlDbType.Int) { Value = batchSize },
                    new SqlParameter("@after", SqlDbType.BigInt) { Value = after },
                    new SqlParameter("@lease", SqlDbType.UniqueIdentifier) { Value = leaseId },
                    new SqlParameter("@leaseSeconds", SqlDbType.Int) { Value = leaseSeconds })
                .ToListAsync(cancellationToken);

        private static string Describe(Exception exception)
        {
            var text = $"{exception.GetType().FullName}: {exception.Message}";
            return text.Length <= ModelBuilderExtensions.MaxErrorLength ? text : text[..ModelBuilderExtensions.MaxErrorLength];
        }

        private static SqlParameter ErrorParameter(string? error)
            => new("@error", SqlDbType.NVarChar, ModelBuilderExtensions.MaxErrorLength) { Value = (object?)error ?? DBNull.Value };

        private static long ParseCursor(string? cursor)
        {
            if (cursor is null)
            {
                return 0;
            }

            return long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var after)
                ? after
                : throw new ArgumentException("The cursor was not returned by this monitor.", nameof(cursor));
        }

        private static IReadOnlyCollection<string>? ParseDestinations(string? destinations)
            => destinations is null ? null : JsonSerializer.Deserialize<string[]>(destinations);

        /// <summary>
        /// Whether <paramref name="messageType"/> is a well-formed type name that this process
        /// cannot load - unlike a malformed one, which makes the row unreadable.
        /// </summary>
        private static bool IsUnknownType(string messageType)
        {
            try
            {
                return Type.GetType(messageType, throwOnError: false) is null;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or BadImageFormatException)
            {
                return false;
            }
        }

        private static UnreadableMessage Unreadable(TContext context, Guid messageId, string messageType, string payload, int attempts)
            => new(
                Source: $"outbox:{context.Model.FindEntityType(typeof(OutboxRecord))?.GetSchemaQualifiedTableName()}",
                MessageId: messageId.ToString(),
                MessageType: messageType,
                Content: payload,
                Attempt: Math.Max(attempts, 1));

        private static async Task<int> ReleaseAsync(TContext context, OutboxSql sql, long sequence, Guid leaseId, string? error, int undo, TimeSpan delay, string? destinations, CancellationToken cancellationToken)
            => await context.Database.ExecuteSqlRawAsync(
                sql.Release,
                [
                    new SqlParameter("@sequence", SqlDbType.BigInt) { Value = sequence },
                    new SqlParameter("@lease", SqlDbType.UniqueIdentifier) { Value = leaseId },
                    new SqlParameter("@undo", SqlDbType.Int) { Value = undo },
                    new SqlParameter("@delaySeconds", SqlDbType.Int) { Value = (int)Math.Min(Math.Ceiling(delay.TotalSeconds), int.MaxValue) },
                    new SqlParameter("@destinations", SqlDbType.NVarChar, ModelBuilderExtensions.MaxDestinationsLength) { Value = (object?)destinations ?? DBNull.Value },
                    ErrorParameter(error),
                ],
                cancellationToken);

        private async Task<List<ClaimedRow>> ClaimAsync(TContext context, OutboxSql sql, Guid leaseId, long after, CancellationToken cancellationToken)
        {
            var rows = await ClaimAsync(context, sql, leaseId, after, options.ClaimBatchSize, (int)options.LeaseDuration.TotalSeconds, cancellationToken);

            // OUTPUT does not guarantee any order: restore the relay order.
            rows.Sort((x, y) => x.Sequence.CompareTo(y.Sequence));
            return rows;
        }

        private OutboxRecord CreateRecord(IIntegrationEvent message)
        {
            ArgumentNullException.ThrowIfNull(message);

            var type = message.GetType();
            var typeName = JsonRoundTrip.TypeName(type);
            if (typeName.Length > ModelBuilderExtensions.MaxMessageTypeLength)
            {
                throw new InvalidOperationException(
                    $"The integration event type name '{typeName}' is longer than the {ModelBuilderExtensions.MaxMessageTypeLength} characters the outbox can store.");
            }

            return new OutboxRecord
            {
                MessageId = Guid.CreateVersion7(),
                MessageType = typeName,
                Payload = JsonSerializer.Serialize(message, type, serializerOptions),
            };
        }

        /// <summary>The integration event a row holds, or <c>null</c> if it cannot be read back.</summary>
        private IIntegrationEvent? TryDeserialize(string messageType, string payload)
        {
            try
            {
                var type = Type.GetType(messageType, throwOnError: false);
                return type is null || !typeof(IIntegrationEvent).IsAssignableFrom(type)
                    ? null
                    : JsonSerializer.Deserialize(payload, type, serializerOptions) as IIntegrationEvent;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or IOException or BadImageFormatException)
            {
                return null;
            }
        }

        /// <summary>
        /// Turns a leased row into the message handed out to the reader, or returns <c>null</c>
        /// after giving it back for later (its type is unknown to this process) or dead-lettering it
        /// (it cannot be read back).
        /// </summary>
        private async Task<SqlServerOutboxMessage?> ToMessageAsync(TContext context, OutboxSql sql, ClaimedRow row, Guid leaseId)
        {
            if (IsUnknownType(row.MessageType))
            {
                logger.LogWarning(
                    "Outbox message {MessageId} has type {MessageType}, unknown to this process: it stays pending and is read again in {RetryDelay}",
                    row.MessageId,
                    row.MessageType,
                    options.UnknownTypeRetryDelay);

                _ = await ReleaseAsync(context, sql, row.Sequence, leaseId, $"Type '{row.MessageType}' is unknown to the process that read it.", undo: 0, options.UnknownTypeRetryDelay, destinations: null, CancellationToken.None);
                return null;
            }

            IIntegrationEvent? message;
            Exception? readError = null;
            try
            {
                var type = Type.GetType(row.MessageType, throwOnError: true)!;
                message = JsonSerializer.Deserialize(row.Payload, type, serializerOptions) as IIntegrationEvent;
            }
            catch (Exception ex)
            {
                message = null;
                readError = ex;
            }

            if (message is null)
            {
                var reason = readError ?? new InvalidOperationException($"Outbox message type '{row.MessageType}' is not an integration event.");
                await DeadLetterUnreadableAsync(context, sql, row, leaseId, reason);
                return null;
            }

            return new SqlServerOutboxMessage(this, row.Sequence, leaseId, row.MessageId, message, row.Attempts, ParseDestinations(row.Destinations));
        }

        /// <summary>
        /// Writes a row that cannot be read back to the error queue, as it is stored, then marks it
        /// processed with <paramref name="reason"/>. If the error queue fails, the row stays pending
        /// and is read again after <see cref="SqlServerOutboxOptions.UnknownTypeRetryDelay"/>.
        /// </summary>
        private async Task DeadLetterUnreadableAsync(TContext context, OutboxSql sql, ClaimedRow row, Guid leaseId, Exception reason)
        {
            logger.LogError(reason, "Outbox message {MessageId} ({MessageType}) cannot be read back: moving it to the error queue", row.MessageId, row.MessageType);

            try
            {
                await errorQueue.PublishUnreadableMessageAsync(Unreadable(context, row.MessageId, row.MessageType, row.Payload, row.Attempts), reason, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error queue failed for unreadable outbox message {MessageId}: it stays pending", row.MessageId);
                _ = await ReleaseAsync(context, sql, row.Sequence, leaseId, Describe(reason), undo: 0, options.UnknownTypeRetryDelay, destinations: null, CancellationToken.None);
                return;
            }

            await MarkProcessedAsync(context, sql, row.Sequence, leaseId, row.MessageId, Describe(reason), CancellationToken.None);
        }

        private async Task MarkProcessedAsync(TContext context, OutboxSql sql, long sequence, Guid leaseId, Guid messageId, string? error, CancellationToken cancellationToken)
        {
            var affected = await context.Database.ExecuteSqlRawAsync(
                sql.Complete,
                [
                    new SqlParameter("@sequence", SqlDbType.BigInt) { Value = sequence },
                    new SqlParameter("@lease", SqlDbType.UniqueIdentifier) { Value = leaseId },
                    ErrorParameter(error),
                ],
                cancellationToken);

            if (affected == 0)
            {
                // The lease expired and another reader took the row over: it may be delivered twice.
                logger.LogWarning(
                    "Outbox message {MessageId} was settled after its lease of {LeaseDuration} expired: another reader may deliver it again",
                    messageId,
                    options.LeaseDuration);
            }
        }

        /// <summary>
        /// Gives back every lease the pass still holds, so those messages do not wait for the lease
        /// to expire: a message never handed out gets its attempt back.
        /// </summary>
        private async Task ReleaseOutstandingAsync(TContext context, OutboxSql sql, List<SqlServerOutboxMessage> outstanding)
        {
            foreach (var message in outstanding.Where(x => !x.Settled))
            {
                try
                {
                    _ = await ReleaseAsync(context, sql, message.Sequence, message.LeaseId, error: null, undo: message.Yielded ? 0 : 1, TimeSpan.Zero, destinations: null, CancellationToken.None);
                    message.Settled = true;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not give back the lease on outbox message {MessageId}: it will be retried once the lease expires", message.MessageId);
                }
            }
        }

        private async Task CleanupIfDueAsync(TContext context, OutboxSql sql, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetTimestamp();
            if (Volatile.Read(ref cleanedOnce) == 1
                && timeProvider.GetElapsedTime(Interlocked.Read(ref lastCleanupTimestamp), now) < options.CleanupInterval)
            {
                return;
            }

            _ = Interlocked.Exchange(ref lastCleanupTimestamp, now);
            Volatile.Write(ref cleanedOnce, 1);

            try
            {
                var deleted = await context.Database.ExecuteSqlRawAsync(
                    sql.Cleanup,
                    [
                        new SqlParameter("@batch", SqlDbType.Int) { Value = options.CleanupBatchSize },
                        new SqlParameter("@retentionSeconds", SqlDbType.Int) { Value = (int)options.Retention.TotalSeconds },
                    ],
                    cancellationToken);

                if (deleted > 0)
                {
                    logger.LogDebug("Deleted {Count} outbox messages processed more than {Retention} ago", deleted, options.Retention);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Cleanup is housekeeping: never let it stop messages from being relayed.
                logger.LogWarning(ex, "Could not delete expired outbox messages: retrying at the next cleanup");
            }
        }

        private bool ShouldPoll()
        {
            var now = timeProvider.GetTimestamp();

            if (Interlocked.Exchange(ref pendingHint, 0) == 1
                || timeProvider.GetElapsedTime(Interlocked.Read(ref lastPollTimestamp), now) >= options.IdlePollInterval)
            {
                _ = Interlocked.Exchange(ref lastPollTimestamp, now);
                return true;
            }

            return false;
        }

        private SqlServerOutboxMessage Own(OutboxMessage message)
        {
            ArgumentNullException.ThrowIfNull(message);

            if (message is not SqlServerOutboxMessage leased || !ReferenceEquals(leased.Owner, this))
            {
                throw new ArgumentException("The message was not read from this outbox.", nameof(message));
            }

            return leased;
        }

        /// <summary>A row as returned by the claim statement's <c>OUTPUT</c> clause.</summary>
        internal sealed class StatisticsRow
        {
            public long Count { get; set; }

            public DateTime? OldestCreatedAt { get; set; }

            public long Waiting { get; set; }

            public int? MaxAttempt { get; set; }
        }

        internal sealed class ClaimedRow
        {
            public long Sequence { get; set; }

            public Guid MessageId { get; set; }

            public string MessageType { get; set; } = string.Empty;

            public string Payload { get; set; } = string.Empty;

            public int Attempts { get; set; }

            public string? Destinations { get; set; }
        }
    }
}
