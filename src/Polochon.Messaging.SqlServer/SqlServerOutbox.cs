using System.Data;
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
    /// <b>Writing.</b> A <see cref="UnitOfWork{TContext}"/> adds its integration events to the
    /// table in the same <c>SaveChanges</c> as the data that raised them (see
    /// <see cref="ITransactionalOutboxWriter"/>): either both are saved or neither is. Publishing
    /// directly through <see cref="PublishMessageAsync"/> also stores the event durably, but in a
    /// transaction of its own.
    /// </para>
    /// <para>
    /// <b>Reading.</b> <see cref="ReadPendingMessagesAsync"/> leases pending rows for
    /// <see cref="SqlServerOutboxOptions.LeaseDuration"/>, so concurrent readers in other processes
    /// never relay the same row at the same time. A lease is only held while the message is being
    /// delivered: <see cref="CompleteAsync"/> marks the row processed, <see cref="AbandonAsync"/>
    /// gives it back for a later attempt, or past <see cref="SqlServerOutboxOptions.MaxAttempts"/>
    /// sends it to the module's <see cref="IErrorQueue"/>. A lease only runs out when the process
    /// holding it dies, and the row is then leased again: delivery is at least once.
    /// </para>
    /// <para>
    /// <b>Cost when idle.</b> The table is read on a relay pass only when this process committed a
    /// message since the last read, or <see cref="SqlServerOutboxOptions.IdlePollInterval"/> has
    /// passed. Processed rows older than <see cref="SqlServerOutboxOptions.Retention"/> are deleted
    /// during those reads, at most every <see cref="SqlServerOutboxOptions.CleanupInterval"/>.
    /// </para>
    /// </remarks>
    /// <typeparam name="TContext">The module's EF Core context, which maps the outbox table.</typeparam>
    public sealed class SqlServerOutbox<TContext> : IOutbox, ITransactionalOutboxWriter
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
        /// <param name="options">Leases, retries, retention and read frequency.</param>
        /// <param name="errorQueue">Where a message is sent once it has used up its delivery attempts.</param>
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
        /// its own. Prefer raising the event on an aggregate committed through a
        /// <see cref="UnitOfWork{TContext}"/>: only then is it saved atomically with the change
        /// that raised it.
        /// </summary>
        /// <param name="message">The integration event to store.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the event is stored.</returns>
        public async ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);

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
        /// Once the message has used up <see cref="SqlServerOutboxOptions.MaxAttempts"/>, it is
        /// sent to the module's <see cref="IErrorQueue"/> with <paramref name="exception"/> and
        /// marked processed. Otherwise it is given back, to be leased again by a later pass.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="message"/> was not read from this outbox.</exception>
        public async ValueTask AbandonAsync(OutboxMessage message, Exception exception, CancellationToken cancellationToken)
        {
            var leased = Own(message);
            ArgumentNullException.ThrowIfNull(exception);

            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);
            var sql = OutboxSql.For(context);

            if (leased.Attempt >= options.MaxAttempts)
            {
                logger.LogError(
                    exception,
                    "Outbox message {MessageId} ({MessageType}) failed delivery attempt {Attempt} of {MaxAttempts}: sending it to the error queue",
                    leased.MessageId,
                    leased.Message.GetType(),
                    leased.Attempt,
                    options.MaxAttempts);

                await DeadLetterAsync(context, sql, leased.Sequence, leased.LeaseId, leased.MessageId, leased.Message, exception, cancellationToken);
            }
            else
            {
                logger.LogWarning(
                    exception,
                    "Outbox message {MessageId} ({MessageType}) failed delivery attempt {Attempt} of {MaxAttempts}: it will be retried",
                    leased.MessageId,
                    leased.Message.GetType(),
                    leased.Attempt,
                    options.MaxAttempts);

                _ = await ReleaseAsync(context, sql, leased.Sequence, leased.LeaseId, Describe(exception), undo: 0, cancellationToken);
            }

            leased.Settled = true;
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

        private static string GetTypeName(Type type) => $"{type.FullName}, {type.Assembly.GetName().Name}";

        private static SqlParameter ErrorParameter(string? error)
            => new("@error", SqlDbType.NVarChar, ModelBuilderExtensions.MaxErrorLength) { Value = (object?)error ?? DBNull.Value };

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
            var typeName = GetTypeName(type);
            if (typeName.Length > ModelBuilderExtensions.MaxMessageTypeLength)
            {
                throw new InvalidOperationException(
                    $"The integration event type name '{typeName}' is longer than the {ModelBuilderExtensions.MaxMessageTypeLength} characters the outbox can store.");
            }

            var payload = JsonSerializer.Serialize(message, type, serializerOptions);
            if (options.VerifyRoundTrip)
            {
                OutboxRoundTrip.Verify(type, typeName, payload, serializerOptions);
            }

            return new OutboxRecord
            {
                MessageId = Guid.CreateVersion7(),
                MessageType = typeName,
                Payload = payload,
            };
        }

        private IIntegrationEvent? Deserialize(string messageType, string payload)
        {
            var type = Type.GetType(messageType, throwOnError: false);
            if (type is null || !typeof(IIntegrationEvent).IsAssignableFrom(type))
            {
                return null;
            }

            return JsonSerializer.Deserialize(payload, type, serializerOptions) as IIntegrationEvent;
        }

        /// <summary>
        /// Turns a leased row into the message handed out to the reader, or dead-letters it and
        /// returns <c>null</c> if it cannot be read back or already used up its attempts.
        /// </summary>
        private async Task<SqlServerOutboxMessage?> ToMessageAsync(TContext context, OutboxSql sql, ClaimedRow row, Guid leaseId)
        {
            IIntegrationEvent? message;
            Exception? readError = null;
            try
            {
                message = Deserialize(row.MessageType, row.Payload);
            }
            catch (Exception ex)
            {
                message = null;
                readError = ex;
            }

            if (message is null)
            {
                var reason = readError ?? new InvalidOperationException($"Outbox message type '{row.MessageType}' is unknown, or not an integration event.");
                logger.LogError(
                    reason,
                    "Outbox message {MessageId} ({MessageType}) cannot be read back: marked processed without delivery, with the reason in its LastError column",
                    row.MessageId,
                    row.MessageType);

                await DeadLetterAsync(context, sql, row.Sequence, leaseId, row.MessageId, message: null, reason, CancellationToken.None);
                return null;
            }

            if (row.Attempts > options.MaxAttempts)
            {
                var reason = new InvalidOperationException(
                    $"Outbox message '{row.MessageId}' was leased {row.Attempts} times, more than the {options.MaxAttempts} allowed, without its delivery ever completing (e.g. the process crashed, or the delivery outlasted the lease): rejected as poison without being delivered again.");
                logger.LogError(reason, "Outbox message {MessageId} ({MessageType}) rejected as poison", row.MessageId, row.MessageType);

                await DeadLetterAsync(context, sql, row.Sequence, leaseId, row.MessageId, message, reason, CancellationToken.None);
                return null;
            }

            return new SqlServerOutboxMessage(this, row.Sequence, leaseId, row.MessageId, message, row.Attempts);
        }

        /// <summary>
        /// Sends <paramref name="message"/> (when it could be read back) to the error queue, then
        /// marks its row processed with <paramref name="reason"/>. If the error queue fails, the
        /// row is given back instead, so the message is not lost.
        /// </summary>
        private async Task DeadLetterAsync(TContext context, OutboxSql sql, long sequence, Guid leaseId, Guid messageId, IIntegrationEvent? message, Exception reason, CancellationToken cancellationToken)
        {
            if (message is not null)
            {
                try
                {
                    await errorQueue.PublishFailedMessageAsync(message, reason, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error queue failed for outbox message {MessageId}: it stays in the outbox for a later attempt", messageId);
                    _ = await ReleaseAsync(context, sql, sequence, leaseId, Describe(reason), undo: 0, cancellationToken);
                    return;
                }
            }

            await MarkProcessedAsync(context, sql, sequence, leaseId, messageId, Describe(reason), cancellationToken);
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

        private async Task<int> ReleaseAsync(TContext context, OutboxSql sql, long sequence, Guid leaseId, string? error, int undo, CancellationToken cancellationToken)
            => await context.Database.ExecuteSqlRawAsync(
                sql.Release,
                [
                    new SqlParameter("@sequence", SqlDbType.BigInt) { Value = sequence },
                    new SqlParameter("@lease", SqlDbType.UniqueIdentifier) { Value = leaseId },
                    new SqlParameter("@undo", SqlDbType.Int) { Value = undo },
                    ErrorParameter(error),
                ],
                cancellationToken);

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
                    _ = await ReleaseAsync(context, sql, message.Sequence, message.LeaseId, error: null, undo: message.Yielded ? 0 : 1, CancellationToken.None);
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
        internal sealed class ClaimedRow
        {
            public long Sequence { get; set; }

            public Guid MessageId { get; set; }

            public string MessageType { get; set; } = string.Empty;

            public string Payload { get; set; } = string.Empty;

            public int Attempts { get; set; }
        }
    }
}
