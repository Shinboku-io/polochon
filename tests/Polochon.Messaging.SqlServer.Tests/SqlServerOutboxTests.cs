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

        /// <summary>Creates the tests over the shared database.</summary>
        public SqlServerOutboxTests(SqlServerFixture fixture)
        {
            this.fixture = fixture;
        }

        /// <inheritdoc/>
        public async ValueTask InitializeAsync()
        {
            fixture.RequireSqlServer();
            _ = await fixture.ExecuteAsync($"DELETE FROM {SqlServerFixture.Table}; DELETE FROM {SqlServerFixture.ErrorTable};");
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
            var outbox = fixture.CreateOutbox(Options());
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
            var outbox = fixture.CreateOutbox(Options());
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
            var first = fixture.CreateOutbox(Options());
            var second = fixture.CreateOutbox(Options());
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
            var outbox = fixture.CreateOutbox(Options());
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
        /// A message retried 10 times - e.g. a destination down - stays pending, never
        /// dead-lettered, and is delivered once the destination is back.
        /// </summary>
        [Fact(DisplayName = "A message retried 10 times stays pending, then is delivered, never dead-lettered")]
        public async Task RetriedMessageStaysPendingUntilDelivered()
        {
            var outbox = fixture.CreateOutbox(Options());
            await CommitAsync(outbox, "failing");

            Guid? messageId = null;
            for (var attempt = 1; attempt <= 10; attempt++)
            {
                var failed = Assert.Single(await ReadAndRetryAsync(outbox, TimeSpan.Zero, ["billing"]));
                Assert.Equal(attempt, failed.Attempt);
                messageId ??= failed.MessageId;
                Assert.Equal(messageId, failed.MessageId);
                Assert.Null(Assert.Single(await fixture.ReadRowsAsync()).ProcessedAt);
            }

            var delivered = Assert.Single(await ReadAndCompleteAsync(outbox));
            Assert.Equal(11, delivered.Attempt);
            Assert.Equal(["billing"], delivered.Destinations);
            Assert.NotNull(Assert.Single(await fixture.ReadRowsAsync()).ProcessedAt);
            Assert.Empty(await fixture.ReadErrorRowsAsync());
        }

        /// <summary>A message retried later is not readable before its delay, and comes back with its remaining destinations.</summary>
        [Fact(DisplayName = "A message retried later waits for its delay and keeps its remaining destinations")]
        public async Task RetriedMessageWaitsForItsDelay()
        {
            var outbox = fixture.CreateOutbox(Options());
            await CommitAsync(outbox, "later");

            var first = Assert.Single(await ReadAndRetryAsync(outbox, TimeSpan.FromMinutes(5), ["billing", "shipping"]));
            Assert.Null(first.Destinations);

            Assert.Empty(await ReadAndCompleteAsync(outbox));
            var row = Assert.Single(await fixture.ReadRowsAsync());
            Assert.Null(row.LeaseId);
            Assert.True(row.LockedUntil > DateTime.UtcNow.AddMinutes(4));
            Assert.Equal("""["billing","shipping"]""", row.Destinations);

            _ = await fixture.ExecuteAsync($"UPDATE {SqlServerFixture.Table} SET [LockedUntil] = DATEADD(second, -1, SYSUTCDATETIME());");
            var retried = Assert.Single(await ReadAndCompleteAsync(outbox));
            Assert.Equal(2, retried.Attempt);
            Assert.Equal(["billing", "shipping"], retried.Destinations);
        }

        /// <summary>The monitor counts and pages through pending messages, waiting ones included.</summary>
        [Fact(DisplayName = "The outbox monitor counts and pages through pending messages, waiting ones included")]
        public async Task MonitorPagesThroughPendingMessages()
        {
            var outbox = fixture.CreateOutbox(Options());
            await CommitAsync(outbox, "m0", "m1", "m2");
            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                if (Payload(pending) == "m0")
                {
                    await outbox.RetryLaterAsync(pending, TimeSpan.FromMinutes(5), ["billing"], CancellationToken.None);
                }
                else if (Payload(pending) == "m2")
                {
                    await outbox.CompleteAsync(pending, CancellationToken.None);
                }
            }

            var first = await outbox.PeekAsync(null, 1, CancellationToken.None);
            var second = await outbox.PeekAsync(first.NextCursor, 1, CancellationToken.None);

            Assert.Equal(QueueMonitorCapabilities.All, outbox.Capabilities);
            Assert.Equal(2, await outbox.CountAsync(CancellationToken.None));
            var waiting = Assert.Single(first.Messages);
            Assert.Contains("m0", waiting.Content, StringComparison.Ordinal);
            Assert.NotNull(waiting.VisibleAt);
            Assert.Equal(["billing"], waiting.Destinations);
            Assert.Equal(1, waiting.Attempt);
            Assert.Contains("m1", Assert.Single(second.Messages).Content, StringComparison.Ordinal);
            Assert.Null(second.Messages[0].VisibleAt);
            Assert.Null(second.NextCursor);
        }

        /// <summary>The statistics count pending rows only, with waiting ones, the oldest and the highest attempt.</summary>
        [Fact(DisplayName = "The outbox statistics count pending messages, waiting ones and the highest attempt")]
        public async Task StatisticsCountPendingMessages()
        {
            var outbox = fixture.CreateOutbox(Options());
            Assert.Equal(new QueueStatistics(0, true, null, 0, null), await outbox.GetStatisticsAsync(CancellationToken.None));
            await CommitAsync(outbox, "waiting", "readable", "done");
            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                if (Payload(pending) == "waiting")
                {
                    await outbox.RetryLaterAsync(pending, TimeSpan.FromMinutes(5), ["billing"], CancellationToken.None);
                }
                else if (Payload(pending) == "done")
                {
                    await outbox.CompleteAsync(pending, CancellationToken.None);
                }
            }

            var statistics = await outbox.GetStatisticsAsync(CancellationToken.None);

            Assert.Equal(2, statistics.Count);
            Assert.True(statistics.IsExactCount);
            Assert.Equal(1, statistics.Waiting);
            Assert.Equal(1, statistics.MaxAttempt);
            Assert.NotNull(statistics.OldestEnqueuedAt);
            Assert.True(statistics.OldestEnqueuedAt > DateTimeOffset.UtcNow.AddMinutes(-5));
        }

        /// <summary>
        /// The mapped table gets its claim, cleanup and abandon indexes, each filtered to the rows
        /// that path reads, so none of them scans the whole outbox.
        /// </summary>
        [Fact(DisplayName = "The outbox and error queue tables are created with their indexes")]
        public async Task OutboxTable_HasItsFilteredIndexes()
        {
            await using var context = await fixture.CreateContextAsync();
            var indexes = await context.Database.SqlQueryRaw<OutboxIndex>(
                    $"""
                    SELECT i.[name] AS [Name], i.[is_unique] AS [IsUnique], i.[filter_definition] AS [Filter]
                    FROM sys.indexes i
                    WHERE i.[object_id] = OBJECT_ID(N'{SqlServerFixture.Table}') AND i.[is_primary_key] = 0
                    """)
                .ToListAsync();

            var table = ModelBuilderExtensions.DefaultTableName;
            Assert.Equal([$"IX_{table}_MessageId", $"IX_{table}_Pending", $"IX_{table}_Processed"], indexes.Select(x => x.Name).Order(StringComparer.Ordinal));
            var abandon = indexes.Single(x => x.Name == $"IX_{table}_MessageId");
            Assert.True(abandon.IsUnique);
            Assert.Equal("([ProcessedAt] IS NULL)", abandon.Filter);
            Assert.Equal("([ProcessedAt] IS NULL)", indexes.Single(x => x.Name == $"IX_{table}_Pending").Filter);
            Assert.Equal("([ProcessedAt] IS NOT NULL)", indexes.Single(x => x.Name == $"IX_{table}_Processed").Filter);

            // The claim index covers the statistics query too.
            var included = await context.Database.SqlQueryRaw<string>(
                    $"""
                    SELECT c.[name] AS [Value]
                    FROM sys.indexes i
                    JOIN sys.index_columns ic ON ic.[object_id] = i.[object_id] AND ic.[index_id] = i.[index_id]
                    JOIN sys.columns c ON c.[object_id] = ic.[object_id] AND c.[column_id] = ic.[column_id]
                    WHERE i.[object_id] = OBJECT_ID(N'{SqlServerFixture.Table}') AND i.[name] = N'IX_{table}_Pending' AND ic.[is_included_column] = 1
                    """)
                .ToListAsync();
            Assert.Equal(["Attempts", "CreatedAt", "LockedUntil"], included.Order(StringComparer.Ordinal));

            // The error queue is purged by failure time.
            var errorTable = ModelBuilderExtensions.DefaultPoisonTableName;
            var errorIndexes = await context.Database.SqlQueryRaw<string>(
                    $"SELECT [name] AS [Value] FROM sys.indexes WHERE [object_id] = OBJECT_ID(N'[{OutboxTestDbContext.Schema}].[{errorTable}]') AND [is_primary_key] = 0")
                .ToListAsync();
            Assert.Equal([$"IX_{errorTable}_FailedAt", $"IX_{errorTable}_Id"], errorIndexes.Order(StringComparer.Ordinal));

            // So is the outbox's error queue.
            var outboxErrorTable = ModelBuilderExtensions.DefaultOutboxErrorTableName;
            var outboxErrorIndexes = await context.Database.SqlQueryRaw<string>(
                    $"SELECT [name] AS [Value] FROM sys.indexes WHERE [object_id] = OBJECT_ID(N'{SqlServerFixture.ErrorTable}') AND [is_primary_key] = 0")
                .ToListAsync();
            Assert.Equal([$"IX_{outboxErrorTable}_FailedAt", $"IX_{outboxErrorTable}_Id"], outboxErrorIndexes.Order(StringComparer.Ordinal));
        }

        /// <summary>
        /// Abandoning from the monitor moves the row to the outbox's error queue table, as stored
        /// and with its remaining destinations, in the same transaction as it is marked processed.
        /// </summary>
        [Fact(DisplayName = "Abandoning an outbox message moves it to the outbox error queue, then marks it processed")]
        public async Task AbandonMovesToOutboxErrorQueue()
        {
            var outbox = fixture.CreateOutbox(Options());
            await CommitAsync(outbox, "give-up");
            _ = await ReadAndRetryAsync(outbox, TimeSpan.FromMinutes(5), ["billing"]);
            var id = Assert.Single((await outbox.PeekAsync(null, 10, CancellationToken.None)).Messages).Id;

            Assert.Equal(AbandonOutcome.Abandoned, await outbox.AbandonAsync(id, "consumer retired", CancellationToken.None));
            Assert.Equal(AbandonOutcome.NotFound, await outbox.AbandonAsync(id, "again", CancellationToken.None));
            Assert.Equal(AbandonOutcome.NotFound, await outbox.AbandonAsync("not-a-guid", "x", CancellationToken.None));

            var row = Assert.Single(await fixture.ReadRowsAsync());
            var error = Assert.Single(await fixture.ReadErrorRowsAsync());
            Assert.Equal(row.MessageId, error.MessageId);
            Assert.Equal(row.MessageType, error.MessageType);
            Assert.Equal(row.Payload, error.Payload);
            Assert.Equal("[\"billing\"]", error.Destinations);
            Assert.Contains("consumer retired", error.Error, StringComparison.Ordinal);
            Assert.NotNull(row.ProcessedAt);
            Assert.Contains("consumer retired", row.LastError, StringComparison.Ordinal);
            Assert.Equal(0, await outbox.CountAsync(CancellationToken.None));
            Assert.Equal(1, await outbox.ErrorQueue.CountAsync(CancellationToken.None));
            Assert.Equal(["billing"], Assert.Single((await outbox.ErrorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages).Destinations);
            Assert.Empty(await ReadAndCompleteAsync(outbox));
        }

        /// <summary>A row a reader holds a live lease on is not abandoned: some destinations may already have it.</summary>
        [Fact(DisplayName = "Abandoning a leased outbox message leaves it pending")]
        public async Task AbandonLeavesLeasedMessage()
        {
            var outbox = fixture.CreateOutbox(Options());
            await CommitAsync(outbox, "in-flight");
            var id = Assert.Single((await outbox.PeekAsync(null, 10, CancellationToken.None)).Messages).Id;
            _ = await fixture.ExecuteAsync($"UPDATE {SqlServerFixture.Table} SET [LeaseId] = NEWID(), [LockedUntil] = DATEADD(second, 60, SYSUTCDATETIME());");

            Assert.Equal(AbandonOutcome.Leased, await outbox.AbandonAsync(id, "too late", CancellationToken.None));

            Assert.Null(Assert.Single(await fixture.ReadRowsAsync()).ProcessedAt);
            Assert.Empty(await fixture.ReadErrorRowsAsync());
        }

        /// <summary>A lease left behind by a crashed reader is taken over once it expires.</summary>
        [Fact]
        public async Task ExpiredLease_IsTakenOver()
        {
            var outbox = fixture.CreateOutbox(Options());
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
            var outbox = fixture.CreateOutbox(Options());
            await CommitAsync(outbox, "crashes-the-reader");
            _ = await fixture.ExecuteAsync($"UPDATE {SqlServerFixture.Table} SET [LeaseId] = NEWID(), [LockedUntil] = DATEADD(second, -1, SYSUTCDATETIME()), [Attempts] = 20;");

            var delivered = Assert.Single(await ReadAndCompleteAsync(outbox));

            Assert.Equal(21, delivered.Attempt);
            Assert.Empty(await fixture.ReadErrorRowsAsync());
        }

        /// <summary>
        /// A row whose JSON cannot be read back is moved to the outbox's error queue table with its
        /// content, in the same transaction as it is marked processed with the reason.
        /// </summary>
        [Fact(DisplayName = "An unreadable row is moved to the outbox error queue with its content, then marked processed")]
        public async Task UnreadableRowIsDeadLettered()
        {
            var outbox = fixture.CreateOutbox(Options());
            _ = await fixture.ExecuteAsync(
                $"INSERT INTO {SqlServerFixture.Table} ([MessageId], [MessageType], [Payload], [Attempts]) VALUES (NEWID(), N'{KnownType}', N'not json', 0);");
            await CommitAsync(outbox, "readable");

            var read = await ReadAndCompleteAsync(outbox);

            Assert.Equal(["readable"], read.Select(Payload));
            var error = Assert.Single(await fixture.ReadErrorRowsAsync());
            Assert.Equal(KnownType, error.MessageType);
            Assert.Equal("not json", error.Payload);
            Assert.Null(error.Destinations);
            Assert.Contains("JsonException", error.Error, StringComparison.Ordinal);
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
            var outbox = fixture.CreateOutbox(Options());
            _ = await fixture.ExecuteAsync(
                $"INSERT INTO {SqlServerFixture.Table} ([MessageId], [MessageType], [Payload], [Attempts]) VALUES (NEWID(), N'Newer.Event, Newer', N'null', 0);");

            Assert.Empty(await ReadAndCompleteAsync(outbox));

            var row = Assert.Single(await fixture.ReadRowsAsync());
            Assert.Null(row.ProcessedAt);
            Assert.Null(row.LeaseId);
            Assert.NotNull(row.LockedUntil);
            Assert.Contains("Newer.Event", row.LastError, StringComparison.Ordinal);
            Assert.Empty(await fixture.ReadErrorRowsAsync());
        }

        /// <summary>
        /// Cleanup deletes only processed rows past their retention, in batches, and never a pending
        /// row however old.
        /// </summary>
        [Fact]
        public async Task Cleanup_DeletesOnlyExpiredProcessedRows_InBatches()
        {
            var time = new FakeTimeProvider();
            var outbox = fixture.CreateOutbox(Options(cleanupBatchSize: 2), time);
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
            var reader = fixture.CreateOutbox(Options(idlePollInterval: TimeSpan.FromSeconds(10)), time);
            var otherProcess = fixture.CreateOutbox(Options());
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
            var writer = fixture.CreateOutbox(Options());
            await CommitAsync(writer, [.. Enumerable.Range(0, 200).Select(i => $"m{i}")]);
            var readers = Enumerable.Range(0, 4).Select(_ => fixture.CreateOutbox(Options(claimBatchSize: 7))).ToList();

            var results = await Task.WhenAll(readers.Select(r => Task.Run(() => ReadAndCompleteAsync(r))));

            var all = results.SelectMany(x => x).Select(Payload).ToList();
            Assert.Equal(200, all.Count);
            Assert.Equal(200, all.Distinct().Count());
        }

        private static SqlServerOutboxOptions Options(int cleanupBatchSize = 500, int claimBatchSize = 50, TimeSpan? idlePollInterval = null)
            => new()
            {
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

        private static async Task<List<OutboxMessage>> ReadAndRetryAsync(IOutboxReader outbox, TimeSpan delay, IReadOnlyCollection<string> remaining)
        {
            var read = new List<OutboxMessage>();
            await foreach (var message in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                read.Add(message);
                await outbox.RetryLaterAsync(message, delay, remaining, CancellationToken.None);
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

        private sealed record OutboxIndex(string Name, bool IsUnique, string? Filter);
    }
}
