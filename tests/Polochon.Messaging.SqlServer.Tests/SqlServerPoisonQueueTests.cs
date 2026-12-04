using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Tests for <see cref="SqlServerPoisonQueue{TContext}"/> against a real SQL Server: invalid and
    /// unreadable messages are stored with their content, reason and origin, and can be paged
    /// through and deleted from the monitor. Skipped unless <see cref="SqlServerFixture.ConnectionStringVariable"/> is set.
    /// </summary>
    public sealed class SqlServerPoisonQueueTests : IClassFixture<SqlServerFixture>, IAsyncLifetime
    {
        private readonly SqlServerFixture fixture;

        /// <summary>Creates the tests over the shared database.</summary>
        public SqlServerPoisonQueueTests(SqlServerFixture fixture)
        {
            this.fixture = fixture;
        }

        /// <inheritdoc/>
        public async ValueTask InitializeAsync()
        {
            fixture.RequireSqlServer();
            _ = await fixture.ExecuteAsync($"DELETE FROM [{OutboxTestDbContext.Schema}].[{ModelBuilderExtensions.DefaultPoisonTableName}];");
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        /// <summary>An invalid integration event is stored with its JSON and the reason.</summary>
        [Fact(DisplayName = "An invalid event is stored in the poison queue with its JSON and the reason")]
        public async Task InvalidEventIsStored()
        {
            var errorQueue = CreateErrorQueue();

            await errorQueue.PublishFailedMessageAsync(new OutboxTestEvent("rejected"), new PoisonMessageException("Quantity must be positive."), CancellationToken.None);

            var message = Assert.Single((await errorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.Contains(nameof(OutboxTestEvent), message.MessageType, StringComparison.Ordinal);
            Assert.Contains("rejected", message.Content, StringComparison.Ordinal);
            Assert.Contains("Quantity must be positive.", message.LastError, StringComparison.Ordinal);
            Assert.Equal(1, await errorQueue.CountAsync(CancellationToken.None));
        }

        /// <summary>An unreadable message is stored as it was found, with its origin.</summary>
        [Fact(DisplayName = "An unreadable message is stored as found, with its origin")]
        public async Task UnreadableMessageIsStored()
        {
            var errorQueue = CreateErrorQueue();

            await errorQueue.PublishUnreadableMessageAsync(
                new UnreadableMessage("inbox:orders", "42", "Gone.Type, Gone", "not json", 3),
                new InvalidOperationException("Invalid envelope."),
                CancellationToken.None);

            await using var context = await fixture.CreateContextAsync();
            var row = Assert.Single(context.Errors);
            Assert.Equal("Gone.Type, Gone", row.MessageType);
            Assert.Equal("not json", row.Content);
            Assert.Equal("inbox:orders", row.Source);
            Assert.Equal("42", row.SourceMessageId);
            Assert.Equal(3, row.Attempt);
            Assert.True(row.FailedAt > DateTime.UtcNow.AddMinutes(-5));
        }

        /// <summary>The monitor pages through the poison queue in order, and deletes a message for good.</summary>
        [Fact(DisplayName = "The poison queue monitor pages in order and deletes a message")]
        public async Task MonitorPagesAndDeletes()
        {
            var errorQueue = CreateErrorQueue();
            for (var i = 0; i < 3; i++)
            {
                await errorQueue.PublishFailedMessageAsync(new OutboxTestEvent($"m{i}"), new InvalidOperationException("x"), CancellationToken.None);
            }

            var first = await errorQueue.PeekAsync(null, 2, CancellationToken.None);
            var second = await errorQueue.PeekAsync(first.NextCursor, 2, CancellationToken.None);

            Assert.Equal(QueueMonitorCapabilities.All, errorQueue.Capabilities);
            Assert.Equal(2, first.Messages.Count);
            Assert.Contains("m0", first.Messages[0].Content, StringComparison.Ordinal);
            Assert.Contains("m2", Assert.Single(second.Messages).Content, StringComparison.Ordinal);
            Assert.Null(second.NextCursor);

            Assert.True(await errorQueue.DeleteAsync(first.Messages[0].Id, CancellationToken.None));
            Assert.False(await errorQueue.DeleteAsync(first.Messages[0].Id, CancellationToken.None));
            Assert.False(await errorQueue.DeleteAsync("not-a-guid", CancellationToken.None));
            Assert.Equal(2, await errorQueue.CountAsync(CancellationToken.None));
        }

        /// <summary>
        /// Two requeues of the same row at once write its event to the inbox once: the row is
        /// deleted first, in a transaction kept open while the event is written (#40).
        /// </summary>
        [Fact(DisplayName = "Concurrent requeues of the same poison row write its event once")]
        public async Task ConcurrentRequeuesWriteOnce()
        {
            var errorQueue = CreateErrorQueue();
            await errorQueue.PublishFailedMessageAsync(new OutboxTestEvent("once"), new InvalidOperationException("handler bug"), CancellationToken.None);
            var id = Assert.Single((await errorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages).Id;
            var inbox = new RecordingInboxWriter { Delay = TimeSpan.FromMilliseconds(300) };

            var results = await Task.WhenAll(
                Task.Run(() => errorQueue.RequeueAsync(id, inbox, CancellationToken.None).AsTask()),
                Task.Run(() => errorQueue.RequeueAsync(id, inbox, CancellationToken.None).AsTask()));

            Assert.Equal([RequeueOutcome.Requeued, RequeueOutcome.NotFound], results.Select(x => x.Outcome).Order());
            Assert.Single(inbox.Received);
            Assert.Equal(0, await errorQueue.CountAsync(CancellationToken.None));
        }

        /// <summary>Requeueing rebuilds the stored event, writes it to the inbox, then deletes the row.</summary>
        [Fact(DisplayName = "Requeueing an poison queue row writes its event to the inbox, then deletes it")]
        public async Task RequeueWritesEventThenDeletesRow()
        {
            var errorQueue = CreateErrorQueue();
            var original = new OutboxTestEvent("again");
            await errorQueue.PublishFailedMessageAsync(original, new InvalidOperationException("handler bug"), CancellationToken.None);
            var id = Assert.Single((await errorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages).Id;
            var inbox = new RecordingInboxWriter();

            var result = await errorQueue.RequeueAsync(id, inbox, CancellationToken.None);

            Assert.Equal(RequeueResult.Requeued, result);
            Assert.Equal(original, Assert.Single(inbox.Received));
            Assert.Equal(0, await errorQueue.CountAsync(CancellationToken.None));
            Assert.Equal(RequeueResult.NotFound, await errorQueue.RequeueAsync(id, inbox, CancellationToken.None));
        }

        /// <summary>A row that does not read back as an integration event, or that the inbox rejects, stays.</summary>
        [Fact(DisplayName = "Requeueing keeps an unreadable row, or one the inbox rejects")]
        public async Task RequeueKeepsUnreadableOrRejectedRows()
        {
            var errorQueue = CreateErrorQueue();
            await errorQueue.PublishUnreadableMessageAsync(
                new UnreadableMessage("inbox:orders", "42", "Gone.Type, Gone", "not json", 3),
                new InvalidOperationException("Invalid envelope."),
                CancellationToken.None);
            await errorQueue.PublishFailedMessageAsync(new OutboxTestEvent("rejected"), new InvalidOperationException("x"), CancellationToken.None);
            var ids = (await errorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages.Select(x => x.Id).ToList();
            var inbox = new RecordingInboxWriter { Rejects = true };

            var unreadable = await errorQueue.RequeueAsync(ids[0], inbox, CancellationToken.None);
            var rejected = await errorQueue.RequeueAsync(ids[1], inbox, CancellationToken.None);

            Assert.Equal(RequeueOutcome.Unreadable, unreadable.Outcome);
            Assert.Equal(RequeueOutcome.RejectedByInbox, rejected.Outcome);
            Assert.Equal(RecordingInboxWriter.Reason, rejected.Reason);
            Assert.Empty(inbox.Received);
            Assert.Equal(2, await errorQueue.CountAsync(CancellationToken.None));
        }

        /// <summary>Purging deletes the rows failed before a time, then every row.</summary>
        [Fact(DisplayName = "Purging the poison queue deletes old rows, then every row")]
        public async Task PurgeDeletesOldRowsThenAll()
        {
            var errorQueue = CreateErrorQueue();
            await errorQueue.PublishFailedMessageAsync(new OutboxTestEvent("old"), new InvalidOperationException("x"), CancellationToken.None);
            await errorQueue.PublishFailedMessageAsync(new OutboxTestEvent("recent"), new InvalidOperationException("x"), CancellationToken.None);
            _ = await fixture.ExecuteAsync(
                $"UPDATE [{OutboxTestDbContext.Schema}].[{ModelBuilderExtensions.DefaultPoisonTableName}] SET [FailedAt] = DATEADD(day, -2, SYSUTCDATETIME()) WHERE [Content] LIKE N'%old%';");

            var old = await errorQueue.PurgeAsync(DateTimeOffset.UtcNow.AddDays(-1), CancellationToken.None);
            var remaining = Assert.Single((await errorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages);
            var rest = await errorQueue.PurgeAsync(null, CancellationToken.None);

            Assert.Equal(1, old);
            Assert.Contains("recent", remaining.Content, StringComparison.Ordinal);
            Assert.Equal(1, rest);
            Assert.Equal(0, await errorQueue.CountAsync(CancellationToken.None));
        }

        private SqlServerPoisonQueue<OutboxTestDbContext> CreateErrorQueue()
            => new(fixture.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqlServerPoisonQueue<OutboxTestDbContext>>.Instance);

        /// <summary>Stands in for a module's inbox: records the events written, or rejects them all.</summary>
        private sealed class RecordingInboxWriter : IInboxWriter
        {
            public const string Reason = "Older version of the event type.";

            public bool Rejects { get; init; }

            public TimeSpan Delay { get; init; }

            public List<IIntegrationEvent> Received { get; } = [];

            public async ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
            {
                await Task.Delay(Delay, cancellationToken);
                lock (Received)
                {
                    Received.Add(message);
                }
            }

            public MessageValidation Validate(IIntegrationEvent message) => Rejects ? MessageValidation.Invalid(Reason) : MessageValidation.Valid;
        }
    }
}
