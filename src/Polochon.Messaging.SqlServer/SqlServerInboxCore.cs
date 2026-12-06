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

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// The implementation of a SQL Server inbox over the table of <typeparamref name="TRecord"/> and its
    /// poison table of <typeparamref name="TPoison"/>: shared by every inbox pair, each with its own
    /// record types (see <see cref="SqlServerInbox{TContext}"/> for its behaviour).
    /// </summary>
    /// <typeparam name="TContext">The module's EF Core context, which maps both tables.</typeparam>
    /// <typeparam name="TRecord">The inbox table's record type.</typeparam>
    /// <typeparam name="TPoison">The poison table's record type.</typeparam>
    internal sealed class SqlServerInboxCore<TContext, TRecord, TPoison> : IInbox, IInboxMonitor
        where TContext : DbContext
        where TRecord : InboxRecordBase, new()
        where TPoison : PoisonRecordBase
    {
        private readonly IServiceScopeFactory scopeFactory;
        private readonly SqlServerInboxOptions options;
        private readonly ILogger logger;
        private readonly TimeProvider timeProvider;
        private readonly JsonSerializerOptions serializerOptions;
        private readonly string mappingCall;

        public SqlServerInboxCore(IServiceScopeFactory scopeFactory, SqlServerInboxOptions options, ILogger logger, TimeProvider timeProvider, string mappingCall)
        {
            this.scopeFactory = scopeFactory;
            this.options = options;
            this.logger = logger;
            this.timeProvider = timeProvider;
            this.mappingCall = mappingCall;
            serializerOptions = options.SerializerOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.General);
        }

        public QueueMonitorCapabilities Capabilities => QueueMonitorCapabilities.All;

        public MessageValidation Validate(IIntegrationEvent message)
        {
            ArgumentNullException.ThrowIfNull(message);

            var typeName = JsonRoundTrip.TypeName(message.GetType());
            if (typeName.Length > ModelBuilderExtensions.MaxMessageTypeLength)
            {
                return MessageValidation.Invalid($"its type name is longer than the {ModelBuilderExtensions.MaxMessageTypeLength} characters the inbox can store.");
            }

            return JsonRoundTrip.Check(message, serializerOptions, options.IncludePayloadInValidationErrors);
        }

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
            _ = Sql(context);

            var type = message.GetType();
            _ = context.Set<TRecord>().Add(new TRecord
            {
                MessageId = Guid.CreateVersion7(),
                MessageType = JsonRoundTrip.TypeName(type),
                Payload = JsonSerializer.Serialize(message, type, serializerOptions),
            });
            _ = await context.SaveChangesAsync(cancellationToken);
        }

        public async IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);
            var sql = Sql(context);

            long after = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                var leaseId = Guid.NewGuid();
                var rows = await ClaimAsync(context, sql, leaseId, after, cancellationToken);
                if (rows.Count == 0)
                {
                    yield break;
                }

                after = rows[^1].Sequence;

                // Rows before this index were handed out or dealt with; the others are given back,
                // with their attempt, if the enumeration stops before reaching them.
                var next = 0;
                Received? current = null;
                var renewal = new LeaseRenewal(this, leaseId, rows[0].Sequence, rows[^1].Sequence);
                try
                {
                    while (next < rows.Count && !cancellationToken.IsCancellationRequested)
                    {
                        current = await ToMessageAsync(context, sql, rows[next++], leaseId);
                        if (current is null)
                        {
                            continue;
                        }

                        yield return current;

                        await current.ReleaseIfUnsettledAsync();
                        current = null;
                    }
                }
                finally
                {
                    await renewal.DisposeAsync();
                    if (current is not null)
                    {
                        await current.ReleaseIfUnsettledAsync();
                    }

                    await ReleaseUnreadAsync(context, sql, rows.Skip(next), leaseId);
                }

                if (rows.Count < options.ClaimBatchSize)
                {
                    yield break;
                }
            }
        }

        public async IAsyncEnumerable<IIntegrationEvent> ReadAllMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var received in ReceiveMessagesAsync(cancellationToken))
            {
                yield return received.Message;

                // The caller is done with it: write the outcome even if it is cancelling now.
                await received.CompleteAsync(CancellationToken.None);
            }
        }

        public async ValueTask<long> CountAsync(CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);
            _ = Sql(context);

            return await context.Set<TRecord>().LongCountAsync(cancellationToken);
        }

        public async ValueTask<QueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);

            var row = (await context.Database.SqlQueryRaw<StatisticsRow>(Sql(context).Statistics).ToListAsync(cancellationToken)).Single();

            return new QueueStatistics(
                row.Count,
                IsExactCount: true,
                row.OldestCreatedAt is { } oldest ? Utc(oldest) : null,
                row.Waiting,
                row.MaxAttempt);
        }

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
            _ = Sql(context);

            var rows = await context.Set<TRecord>().AsNoTracking()
                .Where(x => x.Sequence > after)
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
                    Utc(x.CreatedAt),
                    x.LockedUntil is { } until && until > now ? Utc(until) : null,
                    x.LastError,
                    Destinations: null))
                .ToList();

            return new MessagePage(messages, next);
        }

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
            var sql = Sql(context);

            var abandoned = new InvalidOperationException($"Abandoned from the inbox monitor: {reason}");
            var moved = await context.Database.ExecuteSqlRawAsync(
                sql.Abandon,
                [new SqlParameter("@messageId", SqlDbType.UniqueIdentifier) { Value = id }, .. PoisonParameters(sql, abandoned)],
                cancellationToken);
            if (moved > 0)
            {
                logger.LogInformation("Inbox message {MessageId} abandoned from the monitor and moved to the poison queue: {Reason}", id, reason);
                return true;
            }

            if (await context.Set<TRecord>().AnyAsync(x => x.MessageId == id, cancellationToken))
            {
                logger.LogInformation("Inbox message {MessageId} is being handled: it cannot be abandoned until it is settled", id);
            }

            return false;
        }

        private static async Task<TContext> CreateContextAsync(AsyncServiceScope scope, CancellationToken cancellationToken)
            => await scope.ServiceProvider.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContextAsync(cancellationToken);

        private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

        private static string Describe(Exception exception)
        {
            var text = $"{exception.GetType().FullName}: {exception.Message}";
            return text.Length <= ModelBuilderExtensions.MaxErrorLength ? text : text[..ModelBuilderExtensions.MaxErrorLength];
        }

        /// <summary>
        /// Whether <paramref name="messageType"/> is a well-formed type name that this process cannot
        /// load - unlike a malformed one, which makes the row unreadable.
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

        // The parameters a statement moving a row to the poison table needs, besides the row's key.
        private static SqlParameter[] PoisonParameters(InboxSql sql, Exception reason)
            =>
            [
                new("@poisonId", SqlDbType.UniqueIdentifier) { Value = Guid.CreateVersion7() },
                new("@error", SqlDbType.NVarChar, -1) { Value = reason.ToString() },
                new("@source", SqlDbType.NVarChar, ModelBuilderExtensions.MaxSourceLength) { Value = sql.Source.Length <= ModelBuilderExtensions.MaxSourceLength ? sql.Source : sql.Source[..ModelBuilderExtensions.MaxSourceLength] },
            ];

        private static SqlParameter[] RowParameters(long sequence, Guid leaseId)
            =>
            [
                new("@sequence", SqlDbType.BigInt) { Value = sequence },
                new("@lease", SqlDbType.UniqueIdentifier) { Value = leaseId },
            ];

        private InboxSql Sql(DbContext context) => InboxSql.For<TRecord, TPoison>(context, mappingCall);

        private async Task<List<ClaimedRow>> ClaimAsync(TContext context, InboxSql sql, Guid leaseId, long after, CancellationToken cancellationToken)
        {
            var rows = await context.Database
                .SqlQueryRaw<ClaimedRow>(
                    sql.Claim,
                    new SqlParameter("@batch", SqlDbType.Int) { Value = options.ClaimBatchSize },
                    new SqlParameter("@after", SqlDbType.BigInt) { Value = after },
                    new SqlParameter("@lease", SqlDbType.UniqueIdentifier) { Value = leaseId },
                    new SqlParameter("@leaseSeconds", SqlDbType.Int) { Value = (int)options.LeaseDuration.TotalSeconds })
                .ToListAsync(cancellationToken);

            // OUTPUT does not guarantee any order: restore the insertion order.
            rows.Sort((x, y) => x.Sequence.CompareTo(y.Sequence));
            return rows;
        }

        /// <summary>
        /// Turns a leased row into the message handed out to the reader, or returns <c>null</c> after
        /// giving it back for later (its type is unknown to this process) or moving it to the poison
        /// table (it cannot be read back).
        /// </summary>
        /// <exception cref="Exception">An unreadable row could not be moved to the poison table: it stays leased, and is received again once its lease expires.</exception>
        private async Task<Received?> ToMessageAsync(TContext context, InboxSql sql, ClaimedRow row, Guid leaseId)
        {
            if (row.Attempts > options.AttemptWarningThreshold)
            {
                logger.LogWarning(
                    "Inbox message {MessageId} received {Attempts} times without being handled: it is kept and retried, check why its handling keeps failing",
                    row.MessageId,
                    row.Attempts);
            }

            if (IsUnknownType(row.MessageType))
            {
                // Valid as far as this process can tell: left for a process that knows the type.
                logger.LogWarning(
                    "Inbox message {MessageId} has type {MessageType}, unknown to this process: it stays in the inbox and is received again in {RetryDelay}",
                    row.MessageId,
                    row.MessageType,
                    options.UnknownTypeRetryDelay);

                _ = await ReleaseAsync(context, sql, row.Sequence, leaseId, $"Type '{row.MessageType}' is unknown to the process that read it.", undo: 0, options.UnknownTypeRetryDelay);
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
                var reason = readError ?? new InvalidOperationException($"Inbox message type '{row.MessageType}' is not an integration event.");
                logger.LogWarning(reason, "Inbox message {MessageId} ({MessageType}) cannot be read: moving it to the poison queue", row.MessageId, row.MessageType);

                // Throws if the poison table cannot be written: the row stays, leased until its lease expires.
                if (!await DeadLetterAsync(context, sql, row.Sequence, leaseId, reason, CancellationToken.None))
                {
                    LeaseLost(row.MessageId);
                }

                return null;
            }

            return new Received(this, row.Sequence, leaseId, row.MessageId, message, Math.Max(row.Attempts, 1));
        }

        private async Task<bool> DeadLetterAsync(TContext context, InboxSql sql, long sequence, Guid leaseId, Exception reason, CancellationToken cancellationToken)
            => await context.Database.ExecuteSqlRawAsync(sql.DeadLetter, [.. RowParameters(sequence, leaseId), .. PoisonParameters(sql, reason)], cancellationToken) > 0;

        private async Task<int> ReleaseAsync(TContext context, InboxSql sql, long sequence, Guid leaseId, string? error, int undo, TimeSpan delay)
            => await context.Database.ExecuteSqlRawAsync(
                sql.Release,
                [
                    .. RowParameters(sequence, leaseId),
                    new SqlParameter("@undo", SqlDbType.Int) { Value = undo },
                    new SqlParameter("@delaySeconds", SqlDbType.Int) { Value = (int)Math.Min(Math.Ceiling(delay.TotalSeconds), int.MaxValue) },
                    new SqlParameter("@error", SqlDbType.NVarChar, ModelBuilderExtensions.MaxErrorLength) { Value = (object?)error ?? DBNull.Value },
                ],
                CancellationToken.None);

        /// <summary>Gives back the leased rows never handed out, with their attempt, so they do not wait for the lease to expire.</summary>
        private async Task ReleaseUnreadAsync(TContext context, InboxSql sql, IEnumerable<ClaimedRow> rows, Guid leaseId)
        {
            foreach (var row in rows)
            {
                try
                {
                    _ = await ReleaseAsync(context, sql, row.Sequence, leaseId, error: null, undo: 1, TimeSpan.Zero);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not give back the lease on inbox message {MessageId}: it is received again once the lease expires", row.MessageId);
                }
            }
        }

        /// <summary>Runs <paramref name="work"/> on a context of its own, for a statement settling a message.</summary>
        private async Task<T> WithContextAsync<T>(Func<TContext, InboxSql, Task<T>> work, CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await using var context = await CreateContextAsync(scope, cancellationToken);
            return await work(context, Sql(context));
        }

        private void LeaseLost(Guid messageId)
            => logger.LogWarning(
                "Inbox message {MessageId} was settled after its lease of {LeaseDuration} expired: another reader may handle it again",
                messageId,
                options.LeaseDuration);

        /// <summary>A row as returned by the claim statement's <c>OUTPUT</c> clause.</summary>
        internal sealed class ClaimedRow
        {
            public long Sequence { get; set; }

            public Guid MessageId { get; set; }

            public string MessageType { get; set; } = string.Empty;

            public string Payload { get; set; } = string.Empty;

            public int Attempts { get; set; }
        }

        /// <summary>A row as returned by the statistics statement.</summary>
        internal sealed class StatisticsRow
        {
            public long Count { get; set; }

            public DateTime? OldestCreatedAt { get; set; }

            public long Waiting { get; set; }

            public int? MaxAttempt { get; set; }
        }

        /// <summary>
        /// Keeps a batch's rows leased while they are handed out: extends their lease every half of it,
        /// in one statement for the whole batch (rows settled meanwhile no longer hold it).
        /// </summary>
        private sealed class LeaseRenewal : IAsyncDisposable
        {
            private readonly SqlServerInboxCore<TContext, TRecord, TPoison> inbox;
            private readonly CancellationTokenSource stop = new();
            private readonly Task renewing;

            public LeaseRenewal(SqlServerInboxCore<TContext, TRecord, TPoison> inbox, Guid leaseId, long first, long last)
            {
                this.inbox = inbox;
                renewing = RenewAsync(leaseId, first, last, stop.Token);
            }

            public async ValueTask DisposeAsync()
            {
                await stop.CancelAsync();

                // Waits for a renewal in flight, so the rows are given back after it, not before.
                await renewing;
                stop.Dispose();
            }

            private async Task RenewAsync(Guid leaseId, long first, long last, CancellationToken cancellationToken)
            {
                var interval = inbox.options.LeaseDuration / 2;
                while (true)
                {
                    try
                    {
                        await Task.Delay(interval, inbox.timeProvider, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    try
                    {
                        _ = await inbox.WithContextAsync(
                            (context, sql) => context.Database.ExecuteSqlRawAsync(
                                sql.Renew,
                                [
                                    new SqlParameter("@first", SqlDbType.BigInt) { Value = first },
                                    new SqlParameter("@last", SqlDbType.BigInt) { Value = last },
                                    new SqlParameter("@lease", SqlDbType.UniqueIdentifier) { Value = leaseId },
                                    new SqlParameter("@leaseSeconds", SqlDbType.Int) { Value = (int)inbox.options.LeaseDuration.TotalSeconds },
                                ],
                                CancellationToken.None),
                            CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        // Retried at the next interval; meanwhile, another reader may receive the messages once their lease expires.
                        inbox.logger.LogWarning(ex, "Could not renew the lease on received inbox messages: another reader may receive them before they are settled");
                    }
                }
            }
        }

        /// <summary>A message received from the inbox table: settled through its lease, only while it is still held.</summary>
        private sealed class Received : InboxMessage
        {
            private readonly SqlServerInboxCore<TContext, TRecord, TPoison> inbox;
            private readonly long sequence;
            private readonly Guid leaseId;
            private readonly Guid messageId;
            private bool settled;

            public Received(SqlServerInboxCore<TContext, TRecord, TPoison> inbox, long sequence, Guid leaseId, Guid messageId, IIntegrationEvent message, int attempt)
                : base(messageId.ToString(), message, attempt)
            {
                this.inbox = inbox;
                this.sequence = sequence;
                this.leaseId = leaseId;
                this.messageId = messageId;
            }

            public override async ValueTask CompleteAsync(CancellationToken cancellationToken)
            {
                ThrowIfSettled();

                var deleted = await inbox.WithContextAsync(
                    (context, sql) => context.Database.ExecuteSqlRawAsync(sql.Complete, RowParameters(sequence, leaseId), cancellationToken),
                    cancellationToken);
                settled = true;
                if (deleted == 0)
                {
                    // The lease expired and another reader took the row over: it may be handled twice.
                    inbox.LeaseLost(messageId);
                }
            }

            public override async ValueTask DeadLetterAsync(Exception reason, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(reason);
                ThrowIfSettled();

                // One statement: written to the poison table and deleted, or neither (and this throws).
                var moved = await inbox.WithContextAsync(
                    (context, sql) => inbox.DeadLetterAsync(context, sql, sequence, leaseId, reason, cancellationToken),
                    cancellationToken);
                settled = true;
                if (!moved)
                {
                    inbox.LeaseLost(messageId);
                }
                else
                {
                    inbox.logger.LogError(reason, "Inbox message {MessageType} ({MessageId}) moved to the poison queue", Message.GetType(), messageId);
                }
            }

            public override async ValueTask RetryLaterAsync(Exception reason, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(reason);
                ThrowIfSettled();

                var released = await inbox.WithContextAsync(
                    (context, sql) => inbox.ReleaseAsync(context, sql, sequence, leaseId, Describe(reason), undo: 0, inbox.options.RetryDelay),
                    cancellationToken);
                settled = true;
                if (released == 0)
                {
                    inbox.LeaseLost(messageId);
                }
            }

            /// <summary>Makes the message readable again at once, unless it was settled.</summary>
            public async Task ReleaseIfUnsettledAsync()
            {
                if (settled)
                {
                    return;
                }

                settled = true;
                try
                {
                    _ = await inbox.WithContextAsync(
                        (context, sql) => inbox.ReleaseAsync(context, sql, sequence, leaseId, error: null, undo: 0, TimeSpan.Zero),
                        CancellationToken.None);
                }
                catch (Exception ex)
                {
                    inbox.logger.LogWarning(ex, "Could not give back the lease on inbox message {MessageId}: it is received again once the lease expires", messageId);
                }
            }

            private void ThrowIfSettled()
            {
                if (settled)
                {
                    throw new InvalidOperationException("This inbox message has already been settled.");
                }
            }
        }
    }
}
