using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Persistence;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Tests for <see cref="SqlServerOutbox{TContext}"/> against a real SQL Server: the raw SQL
    /// (leases, table hints, cleanup) is the part an in-memory provider cannot exercise. Skipped
    /// unless <see cref="SqlServerFixture.ConnectionStringVariable"/> is set.
    /// </summary>
    public sealed class SqlServerOutboxTests : IClassFixture<SqlServerFixture>, IAsyncLifetime
    {
        private readonly SqlServerFixture fixture;
        private readonly RecordingErrorQueue errorQueue = new();

        /// <summary>Creates the tests over the shared database.</summary>
        public SqlServerOutboxTests(SqlServerFixture fixture)
        {
            this.fixture = fixture;
        }

        /// <inheritdoc/>
        public async ValueTask InitializeAsync()
        {
            fixture.RequireSqlServer();
            _ = await fixture.ExecuteAsync($"DELETE FROM {SqlServerFixture.Table};");
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        /// <summary>
        /// Events committed through a unit of work are read in commit order, and once completed
        /// are marked processed and never read again.
        /// </summary>
        [Fact]
        public async Task CommittedEvents_AreRead_InOrder_ThenMarkedProcessed()
        {
            var outbox = fixture.CreateOutbox(Options(), errorQueue);
            await CommitAsync(outbox, "first", "second", "third");

            var read = await ReadAndCompleteAsync(outbox);

            Assert.Equal(["first", "second", "third"], read.Select(Payload));
            Assert.All(read, m => Assert.Equal(1, m.Attempt));
            Assert.Empty(await ReadAndCompleteAsync(outbox));
            Assert.All(await fixture.ReadRowsAsync(), row =>
            {
                Assert.NotNull(row.ProcessedAt);
                Assert.Null(row.LeaseId);
                Assert.Null(row.LockedUntil);
                Assert.Equal(1, row.Attempts);
            });
        }

        /// <summary>The unit of work's changes and its outbox rows commit together: one fails, both do.</summary>
        [Fact]
        public async Task OutboxRows_AreNotSaved_WhenTheUnitOfWorkFails()
        {
            var outbox = fixture.CreateOutbox(Options(), errorQueue);
            var existing = new OutboxTestAggregate();
            await using (var context = await fixture.CreateContextAsync())
            {
                _ = context.Aggregates.Add(existing);
                _ = await context.SaveChangesAsync();
            }

            await using (var unitOfWork = CreateUnitOfWork(outbox))
            {
                // Same key as an existing row: SaveChanges fails on the primary key.
                var duplicate = new OutboxTestAggregate(existing.Identifier);
                duplicate.Raise(new OutboxTestEvent("must-not-be-saved"));
                _ = unitOfWork.Context.Aggregates.Add(duplicate);

                _ = await Assert.ThrowsAsync<DbUpdateException>(() => unitOfWork.CommitAsync());
            }

            Assert.Empty(await fixture.ReadRowsAsync());
        }

        /// <summary>
        /// A message leased by one reader is skipped by another until the first gives it back,
        /// which happens as soon as its enumeration ends without settling it.
        /// </summary>
        [Fact]
        public async Task LeasedMessage_IsSkippedByAnotherReader_UntilGivenBack()
        {
            var first = fixture.CreateOutbox(Options(), errorQueue);
            var second = fixture.CreateOutbox(Options(), errorQueue);
            await CommitAsync(first, "leased");

            await using (var enumerator = first.ReadPendingMessagesAsync(CancellationToken.None).GetAsyncEnumerator())
            {
                Assert.True(await enumerator.MoveNextAsync());
                Assert.Equal("leased", Payload(enumerator.Current));

                Assert.Empty(await ReadAndCompleteAsync(second));
            }

            var retried = Assert.Single(await ReadAndCompleteAsync(second));
            Assert.Equal("leased", Payload(retried));
            Assert.Equal(2, retried.Attempt);
        }

        /// <summary>Messages leased but never handed out get their attempt back when given back.</summary>
        [Fact]
        public async Task MessagesNeverHandedOut_GetTheirAttemptBack()
        {
            var outbox = fixture.CreateOutbox(Options(), errorQueue);
            await CommitAsync(outbox, "handed-out", "only-leased");

            await using (var enumerator = outbox.ReadPendingMessagesAsync(CancellationToken.None).GetAsyncEnumerator())
            {
                Assert.True(await enumerator.MoveNextAsync());
                await outbox.CompleteAsync(enumerator.Current, CancellationToken.None);
            }

            var rows = await fixture.ReadRowsAsync();
            Assert.Equal(1, rows[0].Attempts);
            Assert.NotNull(rows[0].ProcessedAt);
            Assert.Equal(0, rows[1].Attempts);
            Assert.Null(rows[1].ProcessedAt);
            Assert.Null(rows[1].LeaseId);
        }

        /// <summary>
        /// A message whose destination is down for 10 attempts stays pending - never dead-lettered -
        /// and is delivered once the destination is back.
        /// </summary>
        [Fact(DisplayName = "A message failing 10 times stays pending, is delivered once the destination is back, and is never dead-lettered")]
        public async Task FailingMessageStaysPendingUntilDelivered()
        {
            var outbox = fixture.CreateOutbox(Options(), errorQueue);
            await CommitAsync(outbox, "failing");

            Guid? messageId = null;
            for (var attempt = 1; attempt <= 10; attempt++)
            {
                var failed = Assert.Single(await ReadAndAbandonAsync(outbox, $"failure {attempt}"));
                Assert.Equal(attempt, failed.Attempt);
                messageId ??= failed.MessageId;
                Assert.Equal(messageId, failed.MessageId);

                var row = Assert.Single(await fixture.ReadRowsAsync());
                Assert.Null(row.ProcessedAt);
                Assert.Contains($"failure {attempt}", row.LastError, StringComparison.Ordinal);
            }

            var delivered = Assert.Single(await ReadAndCompleteAsync(outbox));
            Assert.Equal(11, delivered.Attempt);
            Assert.NotNull(Assert.Single(await fixture.ReadRowsAsync()).ProcessedAt);
            Assert.Empty(errorQueue.Failures);
            Assert.Empty(errorQueue.Unreadable);
        }

        /// <summary>An abandoned message waits for its retry delay before it is leased again.</summary>
        [Fact(DisplayName = "An abandoned message is not leased again before its retry delay")]
        public async Task AbandonedMessageWaitsForItsRetryDelay()
        {
            var outbox = fixture.CreateOutbox(Options(retryDelaySeconds: 60), errorQueue);
            await CommitAsync(outbox, "later");

            _ = Assert.Single(await ReadAndAbandonAsync(outbox, "destination down"));

            Assert.Empty(await ReadAndCompleteAsync(outbox));
            var row = Assert.Single(await fixture.ReadRowsAsync());
            Assert.Null(row.LeaseId);
            Assert.NotNull(row.LockedUntil);

            _ = await fixture.ExecuteAsync($"UPDATE {SqlServerFixture.Table} SET [LockedUntil] = DATEADD(second, -1, SYSUTCDATETIME());");
            Assert.Equal(2, Assert.Single(await ReadAndCompleteAsync(outbox)).Attempt);
        }

        /// <summary>A lease left behind by a crashed reader is taken over once it expires.</summary>
        [Fact]
        public async Task ExpiredLease_IsTakenOver()
        {
            var outbox = fixture.CreateOutbox(Options(), errorQueue);
            await CommitAsync(outbox, "orphaned");
            _ = await fixture.ExecuteAsync($"UPDATE {SqlServerFixture.Table} SET [LeaseId] = NEWID(), [LockedUntil] = DATEADD(second, 60, SYSUTCDATETIME()), [Attempts] = 1;");

            Assert.Empty(await ReadAndCompleteAsync(outbox));

            _ = await fixture.ExecuteAsync($"UPDATE {SqlServerFixture.Table} SET [LockedUntil] = DATEADD(second, -1, SYSUTCDATETIME());");

            var taken = Assert.Single(await ReadAndCompleteAsync(outbox));
            Assert.Equal("orphaned", Payload(taken));
            Assert.Equal(2, taken.Attempt);
        }

        /// <summary>A message whose lease expired on many attempts is still a valid message: handed out again, not rejected.</summary>
        [Fact(DisplayName = "A message leased past the warning threshold is still delivered, not rejected")]
        public async Task MessageLeasedManyTimesIsStillDelivered()
        {
            var outbox = fixture.CreateOutbox(Options(), errorQueue);
            await CommitAsync(outbox, "crashes-the-reader");
            _ = await fixture.ExecuteAsync($"UPDATE {SqlServerFixture.Table} SET [LeaseId] = NEWID(), [LockedUntil] = DATEADD(second, -1, SYSUTCDATETIME()), [Attempts] = 20;");

            var delivered = Assert.Single(await ReadAndCompleteAsync(outbox));

            Assert.Equal(21, delivered.Attempt);
            Assert.Empty(errorQueue.Failures);
        }

        /// <summary>A row whose JSON cannot be read back is sent to the error queue with its content, then marked processed with the reason.</summary>
        [Fact(DisplayName = "An unreadable row is dead-lettered with its content, then marked processed")]
        public async Task UnreadableRowIsDeadLettered()
        {
            var outbox = fixture.CreateOutbox(Options(), errorQueue);
            _ = await fixture.ExecuteAsync(
                $"INSERT INTO {SqlServerFixture.Table} ([MessageId], [MessageType], [Payload], [Attempts]) VALUES (NEWID(), N'{KnownType}', N'not json', 0);");
            await CommitAsync(outbox, "readable");

            var read = await ReadAndCompleteAsync(outbox);

            Assert.Equal(["readable"], read.Select(Payload));
            Assert.Empty(errorQueue.Failures);
            var (message, exception) = Assert.Single(errorQueue.Unreadable);
            Assert.Equal(KnownType, message.MessageType);
            Assert.Equal("not json", message.Content);
            Assert.Contains(ModelBuilderExtensions.DefaultTableName, message.Source, StringComparison.Ordinal);
            Assert.IsAssignableFrom<System.Text.Json.JsonException>(exception);
            var unreadable = (await fixture.ReadRowsAsync())[0];
            Assert.NotNull(unreadable.ProcessedAt);
            Assert.False(string.IsNullOrEmpty(unreadable.LastError));
        }

        /// <summary>
        /// A row whose type this process does not know (e.g. written by a newer version) stays
        /// pending, retried after its delay - never dead-lettered.
        /// </summary>
        [Fact(DisplayName = "A row of an unknown type stays pending and is retried, not dead-lettered")]
        public async Task UnknownTypeRowStaysPending()
        {
            var outbox = fixture.CreateOutbox(Options(retryDelaySeconds: 60), errorQueue);
            _ = await fixture.ExecuteAsync(
                $"INSERT INTO {SqlServerFixture.Table} ([MessageId], [MessageType], [Payload], [Attempts]) VALUES (NEWID(), N'Newer.Event, Newer', N'null', 0);");

            Assert.Empty(await ReadAndCompleteAsync(outbox));

            var row = Assert.Single(await fixture.ReadRowsAsync());
            Assert.Null(row.ProcessedAt);
            Assert.Null(row.LeaseId);
            Assert.NotNull(row.LockedUntil);
            Assert.Contains("Newer.Event", row.LastError, StringComparison.Ordinal);
            Assert.Empty(errorQueue.Unreadable);
            Assert.Empty(errorQueue.Failures);
        }

        /// <summary>When the error queue fails, an unreadable row stays pending, to be tried again later.</summary>
        [Fact(DisplayName = "An unreadable row stays pending when the error queue fails")]
        public async Task UnreadableRowStaysPendingWhenErrorQueueFails()
        {
            var failingQueue = new RecordingErrorQueue { Fail = true };
            var outbox = fixture.CreateOutbox(Options(), failingQueue);
            _ = await fixture.ExecuteAsync(
                $"INSERT INTO {SqlServerFixture.Table} ([MessageId], [MessageType], [Payload], [Attempts]) VALUES (NEWID(), N'{KnownType}', N'not json', 0);");

            Assert.Empty(await ReadAndCompleteAsync(outbox));

            var row = Assert.Single(await fixture.ReadRowsAsync());
            Assert.Null(row.ProcessedAt);
            Assert.Null(row.LeaseId);

            failingQueue.Fail = false;
            Assert.Empty(await ReadAndCompleteAsync(outbox));
            Assert.Single(failingQueue.Unreadable);
            Assert.NotNull(Assert.Single(await fixture.ReadRowsAsync()).ProcessedAt);
        }

        /// <summary>
        /// Cleanup deletes only processed rows past their retention, in batches, and never a pending
        /// row however old.
        /// </summary>
        [Fact]
        public async Task Cleanup_DeletesOnlyExpiredProcessedRows_InBatches()
        {
            var time = new FakeTimeProvider();
            var outbox = fixture.CreateOutbox(Options(cleanupBatchSize: 2), errorQueue, time);
            var oldProcessed = $"INSERT INTO {SqlServerFixture.Table} ([MessageId], [MessageType], [Payload], [Attempts], [CreatedAt], [ProcessedAt]) VALUES (NEWID(), N'Old.Processed, X', N'null', 1, DATEADD(day, -3, SYSUTCDATETIME()), DATEADD(day, -2, SYSUTCDATETIME()));";
            _ = await fixture.ExecuteAsync(oldProcessed + oldProcessed + oldProcessed);
            _ = await fixture.ExecuteAsync(
                $"INSERT INTO {SqlServerFixture.Table} ([MessageId], [MessageType], [Payload], [Attempts], [ProcessedAt]) VALUES (NEWID(), N'Recent.Processed, X', N'null', 1, SYSUTCDATETIME());");
            _ = await fixture.ExecuteAsync(
                $"INSERT INTO {SqlServerFixture.Table} ([MessageId], [MessageType], [Payload], [Attempts], [CreatedAt], [LockedUntil], [LeaseId]) VALUES (NEWID(), N'Old.Pending, X', N'null', 1, DATEADD(day, -30, SYSUTCDATETIME()), DATEADD(minute, 5, SYSUTCDATETIME()), NEWID());");

            _ = await ReadAndCompleteAsync(outbox);
            Assert.Equal(1, (await fixture.ReadRowsAsync()).Count(x => x.MessageType == "Old.Processed, X"));

            // Not due again yet: nothing more is deleted.
            time.Advance(TimeSpan.FromMinutes(1));
            _ = await ReadAndCompleteAsync(outbox);
            Assert.Equal(1, (await fixture.ReadRowsAsync()).Count(x => x.MessageType == "Old.Processed, X"));

            time.Advance(TimeSpan.FromMinutes(5));
            _ = await ReadAndCompleteAsync(outbox);

            var remaining = (await fixture.ReadRowsAsync()).Select(x => x.MessageType).ToList();
            Assert.Equal(["Recent.Processed, X", "Old.Pending, X"], remaining);
        }

        /// <summary>
        /// The table is only read when this process committed something, or once the idle poll
        /// interval has passed - so a row written by another process waits for that interval.
        /// </summary>
        [Fact]
        public async Task IdleReader_OnlyReadsTheTable_AfterACommit_OrTheIdlePollInterval()
        {
            var time = new FakeTimeProvider();
            var reader = fixture.CreateOutbox(Options(idlePollInterval: TimeSpan.FromSeconds(10)), errorQueue, time);
            var otherProcess = fixture.CreateOutbox(Options(), errorQueue);
            Assert.Empty(await ReadAndCompleteAsync(reader));

            await otherProcess.PublishMessageAsync(new OutboxTestEvent("from-elsewhere"), CancellationToken.None);
            Assert.Empty(await ReadAndCompleteAsync(reader));

            time.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(["from-elsewhere"], (await ReadAndCompleteAsync(reader)).Select(Payload));

            await CommitAsync(reader, "committed-here");
            Assert.Equal(["committed-here"], (await ReadAndCompleteAsync(reader)).Select(Payload));
        }

        /// <summary>Concurrent readers split the pending rows between them: none is read twice.</summary>
        [Fact]
        public async Task ConcurrentReaders_NeverReadTheSameMessage()
        {
            var writer = fixture.CreateOutbox(Options(), errorQueue);
            await CommitAsync(writer, [.. Enumerable.Range(0, 200).Select(i => $"m{i}")]);
            var readers = Enumerable.Range(0, 4).Select(_ => fixture.CreateOutbox(Options(claimBatchSize: 7), errorQueue)).ToList();

            var results = await Task.WhenAll(readers.Select(r => Task.Run(() => ReadAndCompleteAsync(r))));

            var all = results.SelectMany(x => x).Select(Payload).ToList();
            Assert.Equal(200, all.Count);
            Assert.Equal(200, all.Distinct().Count());
        }

        private static SqlServerOutboxOptions Options(int retryDelaySeconds = 0, int cleanupBatchSize = 500, int claimBatchSize = 50, TimeSpan? idlePollInterval = null)
            => new()
            {
                RetryDelay = TimeSpan.FromSeconds(retryDelaySeconds),
                CleanupBatchSize = cleanupBatchSize,
                ClaimBatchSize = claimBatchSize,
                IdlePollInterval = idlePollInterval ?? TimeSpan.Zero,
            };

        private static readonly string KnownType = $"{typeof(OutboxTestEvent).FullName}, {typeof(OutboxTestEvent).Assembly.GetName().Name}";

        private static string Payload(OutboxMessage message) => ((OutboxTestEvent)message.Message).Payload;

        private static async Task<List<OutboxMessage>> ReadAndCompleteAsync(IOutboxReader outbox)
        {
            var read = new List<OutboxMessage>();
            await foreach (var message in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                read.Add(message);
                await outbox.CompleteAsync(message, CancellationToken.None);
            }

            return read;
        }

        private static async Task<List<OutboxMessage>> ReadAndAbandonAsync(IOutboxReader outbox, string failure)
        {
            var read = new List<OutboxMessage>();
            await foreach (var message in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                read.Add(message);
                await outbox.AbandonAsync(message, new InvalidOperationException(failure), CancellationToken.None);
            }

            return read;
        }

        private UnitOfWork<OutboxTestDbContext> CreateUnitOfWork(SqlServerOutbox<OutboxTestDbContext> outbox)
            => new(
                fixture.Services.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>(),
                outbox,
                fixture.Services.GetRequiredService<INotificationPublisher>());

        private async Task CommitAsync(SqlServerOutbox<OutboxTestDbContext> outbox, params string[] payloads)
        {
            await using var unitOfWork = CreateUnitOfWork(outbox);
            var aggregate = new OutboxTestAggregate();
            foreach (var payload in payloads)
            {
                aggregate.Raise(new OutboxTestEvent(payload));
            }

            _ = unitOfWork.Context.Aggregates.Add(aggregate);
            await unitOfWork.CommitAsync();
        }
    }
}
