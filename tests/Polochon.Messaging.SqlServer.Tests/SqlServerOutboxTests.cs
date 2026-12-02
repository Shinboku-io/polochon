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
        /// An abandoned message is retried with its next attempt number; once it has used up its
        /// attempts, it goes to the error queue and is marked processed with the reason.
        /// </summary>
        [Fact]
        public async Task AbandonedMessage_IsRetried_ThenDeadLettered()
        {
            var outbox = fixture.CreateOutbox(Options(maxAttempts: 2), errorQueue);
            await CommitAsync(outbox, "failing");

            var firstAttempt = Assert.Single(await ReadAndAbandonAsync(outbox, "first failure"));
            Assert.Equal(1, firstAttempt.Attempt);
            var row = Assert.Single(await fixture.ReadRowsAsync());
            Assert.Null(row.ProcessedAt);
            Assert.Contains("first failure", row.LastError, StringComparison.Ordinal);
            Assert.Empty(errorQueue.Failures);

            var secondAttempt = Assert.Single(await ReadAndAbandonAsync(outbox, "second failure"));
            Assert.Equal(2, secondAttempt.Attempt);
            Assert.Equal(firstAttempt.MessageId, secondAttempt.MessageId);

            var (message, exception) = Assert.Single(errorQueue.Failures);
            Assert.Equal("failing", ((OutboxTestEvent)message).Payload);
            Assert.Equal("second failure", exception.Message);
            row = Assert.Single(await fixture.ReadRowsAsync());
            Assert.NotNull(row.ProcessedAt);
            Assert.Contains("second failure", row.LastError, StringComparison.Ordinal);
            Assert.Empty(await ReadAndCompleteAsync(outbox));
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

        /// <summary>A message whose lease expired on every attempt is rejected as poison, not delivered again.</summary>
        [Fact]
        public async Task MessageLeasedPastMaxAttempts_IsRejectedAsPoison()
        {
            var outbox = fixture.CreateOutbox(Options(maxAttempts: 3), errorQueue);
            await CommitAsync(outbox, "poison");
            _ = await fixture.ExecuteAsync($"UPDATE {SqlServerFixture.Table} SET [LeaseId] = NEWID(), [LockedUntil] = DATEADD(second, -1, SYSUTCDATETIME()), [Attempts] = 3;");

            Assert.Empty(await ReadAndCompleteAsync(outbox));

            var (message, exception) = Assert.Single(errorQueue.Failures);
            Assert.Equal("poison", ((OutboxTestEvent)message).Payload);
            Assert.Contains("poison", exception.Message, StringComparison.Ordinal);
            Assert.NotNull(Assert.Single(await fixture.ReadRowsAsync()).ProcessedAt);
        }

        /// <summary>A row whose type cannot be loaded is marked processed with the reason, never handed out.</summary>
        [Fact]
        public async Task UnreadableMessage_IsMarkedProcessed_WithTheReason()
        {
            var outbox = fixture.CreateOutbox(Options(), errorQueue);
            _ = await fixture.ExecuteAsync(
                $"INSERT INTO {SqlServerFixture.Table} ([MessageId], [MessageType], [Payload], [Attempts]) VALUES (NEWID(), N'Unknown.Event, Unknown', N'null', 0);");
            await CommitAsync(outbox, "readable");

            var read = await ReadAndCompleteAsync(outbox);

            Assert.Equal(["readable"], read.Select(Payload));
            Assert.Empty(errorQueue.Failures);
            var unreadable = (await fixture.ReadRowsAsync())[0];
            Assert.NotNull(unreadable.ProcessedAt);
            Assert.Contains("Unknown.Event", unreadable.LastError, StringComparison.Ordinal);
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

        private static SqlServerOutboxOptions Options(int maxAttempts = 5, int cleanupBatchSize = 500, int claimBatchSize = 50, TimeSpan? idlePollInterval = null)
            => new()
            {
                MaxAttempts = maxAttempts,
                CleanupBatchSize = cleanupBatchSize,
                ClaimBatchSize = claimBatchSize,
                IdlePollInterval = idlePollInterval ?? TimeSpan.Zero,
            };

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
