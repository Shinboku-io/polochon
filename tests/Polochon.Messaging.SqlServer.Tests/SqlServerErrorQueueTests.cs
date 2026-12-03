using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Polochon.Abstractions.Messaging;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Tests for <see cref="SqlServerErrorQueue{TContext}"/> against a real SQL Server: invalid and
    /// unreadable messages are stored with their content, reason and origin, and can be paged
    /// through and deleted from the monitor. Skipped unless <see cref="SqlServerFixture.ConnectionStringVariable"/> is set.
    /// </summary>
    public sealed class SqlServerErrorQueueTests : IClassFixture<SqlServerFixture>, IAsyncLifetime
    {
        private readonly SqlServerFixture fixture;

        /// <summary>Creates the tests over the shared database.</summary>
        public SqlServerErrorQueueTests(SqlServerFixture fixture)
        {
            this.fixture = fixture;
        }

        /// <inheritdoc/>
        public async ValueTask InitializeAsync()
        {
            fixture.RequireSqlServer();
            _ = await fixture.ExecuteAsync($"DELETE FROM [{OutboxTestDbContext.Schema}].[{ModelBuilderExtensions.DefaultErrorTableName}];");
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        /// <summary>An invalid integration event is stored with its JSON and the reason.</summary>
        [Fact(DisplayName = "An invalid event is stored in the error queue with its JSON and the reason")]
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

        /// <summary>The monitor pages through the error queue in order, and deletes a message for good.</summary>
        [Fact(DisplayName = "The error queue monitor pages in order and deletes a message")]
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

        /// <summary>The outbox dead-letters an unreadable row into the SQL Server error queue.</summary>
        [Fact(DisplayName = "An unreadable outbox row lands in the SQL Server error queue")]
        public async Task UnreadableOutboxRowLandsInTheErrorQueue()
        {
            var errorQueue = CreateErrorQueue();
            var outbox = fixture.CreateOutbox(new SqlServerOutboxOptions { IdlePollInterval = TimeSpan.Zero }, errorQueue);
            var knownType = JsonRoundTrip.TypeName(typeof(OutboxTestEvent));
            _ = await fixture.ExecuteAsync($"DELETE FROM {SqlServerFixture.Table};");
            _ = await fixture.ExecuteAsync(
                $"INSERT INTO {SqlServerFixture.Table} ([MessageId], [MessageType], [Payload], [Attempts]) VALUES (NEWID(), N'{knownType}', N'not json', 0);");

            await foreach (var _ in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
            }

            var message = Assert.Single((await errorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.Equal(knownType, message.MessageType);
            Assert.Equal("not json", message.Content);
        }

        private SqlServerErrorQueue<OutboxTestDbContext> CreateErrorQueue()
            => new(fixture.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqlServerErrorQueue<OutboxTestDbContext>>.Instance);
    }
}
