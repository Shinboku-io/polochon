using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Persistence;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Tests for <see cref="SqlServerOutboxErrorQueue{TContext}"/> against a real SQL Server: the
    /// event bus's dead-lettering, and requeueing back to the outbox in one transaction, once.
    /// Skipped unless <see cref="SqlServerFixture.ConnectionStringVariable"/> is set.
    /// </summary>
    public sealed class SqlServerOutboxErrorQueueTests : IClassFixture<SqlServerFixture>, IAsyncLifetime
    {
        private readonly SqlServerFixture fixture;

        /// <summary>Creates the tests over the shared database.</summary>
        public SqlServerOutboxErrorQueueTests(SqlServerFixture fixture)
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
        /// The event bus's dead-lettering moves a leased row to the error queue with the remaining
        /// destinations given, in the same transaction as it is marked processed.
        /// </summary>
        [Fact(DisplayName = "Dead-lettering a leased row moves it to the outbox error queue with its remaining destinations")]
        public async Task DeadLetterMovesLeasedRow()
        {
            var outbox = fixture.CreateOutbox(Options());
            await CommitAsync(outbox, "given-up");

            await foreach (var message in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                await outbox.DeadLetterAsync(message, ["billing", "stock"], new InvalidOperationException("Gave up."), CancellationToken.None);
            }

            var row = Assert.Single(await fixture.ReadRowsAsync());
            var error = Assert.Single(await fixture.ReadErrorRowsAsync());
            Assert.NotNull(row.ProcessedAt);
            Assert.Equal(row.MessageId, error.MessageId);
            Assert.Equal("[\"billing\",\"stock\"]", error.Destinations);
            Assert.Equal(1, error.Attempts);
            Assert.Contains("Gave up.", error.Error, StringComparison.Ordinal);
        }

        /// <summary>
        /// Requeueing puts the message back into the outbox, with the same message id and its
        /// remaining destinations, and deletes it from the error queue; the relay reads it again.
        /// </summary>
        [Fact(DisplayName = "Requeueing an outbox error puts it back into the outbox for its remaining destinations")]
        public async Task RequeuePutsMessageBackIntoTheOutbox()
        {
            var outbox = fixture.CreateOutbox(Options());
            await CommitAsync(outbox, "again");
            await DeadLetterAllAsync(outbox, ["billing"]);
            var originalId = Assert.Single(await fixture.ReadRowsAsync()).MessageId;
            var id = Assert.Single((await outbox.ErrorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages).Id;

            Assert.Equal(RequeueResult.Requeued, await outbox.ErrorQueue.RequeueAsync(id, CancellationToken.None));
            Assert.Equal(RequeueResult.NotFound, await outbox.ErrorQueue.RequeueAsync(id, CancellationToken.None));

            Assert.Empty(await fixture.ReadErrorRowsAsync());
            var read = Assert.Single(await ReadAndCompleteAsync(outbox));
            Assert.Equal("again", ((OutboxTestEvent)read.Message).Payload);
            Assert.Equal(originalId, read.MessageId);
            Assert.Equal(["billing"], read.Destinations);
            Assert.Equal(1, read.Attempt);
        }

        /// <summary>Two requeues of the same error at once put it back into the outbox once.</summary>
        [Fact(DisplayName = "Concurrent requeues of the same outbox error put it back once")]
        public async Task ConcurrentRequeuesPutBackOnce()
        {
            var outbox = fixture.CreateOutbox(Options());
            await CommitAsync(outbox, "once");
            await DeadLetterAllAsync(outbox, ["billing"]);
            var id = Assert.Single((await outbox.ErrorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages).Id;

            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => outbox.ErrorQueue.RequeueAsync(id, CancellationToken.None).AsTask())));

            Assert.Equal(RequeueOutcome.Requeued, Assert.Single(results, x => x.Outcome == RequeueOutcome.Requeued).Outcome);
            Assert.All(results.Where(x => x.Outcome != RequeueOutcome.Requeued), x => Assert.Equal(RequeueOutcome.NotFound, x.Outcome));
            Assert.Single(await ReadAndCompleteAsync(outbox));
        }

        /// <summary>A row whose type this process does not know cannot be requeued: it stays.</summary>
        [Fact(DisplayName = "Requeueing keeps an outbox error whose type is unknown")]
        public async Task RequeueKeepsUnknownType()
        {
            var outbox = fixture.CreateOutbox(Options());
            _ = await fixture.ExecuteAsync(
                $"INSERT INTO {SqlServerFixture.ErrorTable} ([Id], [MessageId], [MessageType], [Payload], [Error], [Attempts]) VALUES (NEWID(), NEWID(), N'Newer.Event, Newer', N'[]', N'x', 1);");
            var id = Assert.Single((await outbox.ErrorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages).Id;

            var result = await outbox.ErrorQueue.RequeueAsync(id, CancellationToken.None);

            Assert.Equal(RequeueOutcome.Unreadable, result.Outcome);
            Assert.Single(await fixture.ReadErrorRowsAsync());
            Assert.Empty(await fixture.ReadRowsAsync());
        }

        /// <summary>Errors can be deleted one by one, or purged by failure time.</summary>
        [Fact(DisplayName = "Outbox errors can be deleted and purged")]
        public async Task DeleteAndPurge()
        {
            var outbox = fixture.CreateOutbox(Options());
            await CommitAsync(outbox, "first", "second", "third");
            await DeadLetterAllAsync(outbox, ["billing"]);
            var ids = (await outbox.ErrorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages.Select(x => x.Id).ToList();

            Assert.True(await outbox.ErrorQueue.DeleteAsync(ids[0], CancellationToken.None));
            Assert.False(await outbox.ErrorQueue.DeleteAsync(ids[0], CancellationToken.None));
            Assert.Equal(0, await outbox.ErrorQueue.PurgeAsync(DateTimeOffset.UtcNow.AddDays(-1), CancellationToken.None));
            Assert.Equal(2, await outbox.ErrorQueue.PurgeAsync(null, CancellationToken.None));
            Assert.Equal(0, await outbox.ErrorQueue.CountAsync(CancellationToken.None));
        }

        private static SqlServerOutboxOptions Options() => new() { IdlePollInterval = TimeSpan.Zero };

        private static async Task DeadLetterAllAsync(IOutboxReader outbox, IReadOnlyCollection<string> remaining)
        {
            await foreach (var message in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                await outbox.DeadLetterAsync(message, remaining, new InvalidOperationException("Gave up."), CancellationToken.None);
            }
        }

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

        private async Task CommitAsync(SqlServerOutbox<OutboxTestDbContext> outbox, params string[] payloads)
        {
            await using var unitOfWork = new UnitOfWork<OutboxTestDbContext>(
                fixture.Services.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>(),
                outbox,
                fixture.Services.GetRequiredService<INotificationPublisher>());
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
