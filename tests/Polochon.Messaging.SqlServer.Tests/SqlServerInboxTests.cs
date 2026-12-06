using Polochon.Abstractions.Messaging;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Tests for <see cref="SqlServerInbox{TContext}"/> and its <see cref="SqlServerPoisonQueue{TContext}"/>
    /// against a real SQL Server: leases, retries, the moves to the poison table and the monitor. Skipped
    /// unless <see cref="SqlServerFixture.ConnectionStringVariable"/> is set.
    /// </summary>
    public sealed class SqlServerInboxTests : IClassFixture<SqlServerFixture>, IAsyncLifetime
    {
        private static readonly string EventType = JsonRoundTrip.TypeName(typeof(OutboxTestEvent));

        private readonly SqlServerFixture fixture;

        /// <summary>Creates the tests over the shared database.</summary>
        public SqlServerInboxTests(SqlServerFixture fixture)
        {
            this.fixture = fixture;
        }

        /// <inheritdoc/>
        public async ValueTask InitializeAsync()
        {
            fixture.RequireSqlServer();
            _ = await fixture.ExecuteAsync($"DELETE FROM {SqlServerFixture.InboxTable}; DELETE FROM {SqlServerFixture.PoisonTable};");
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        /// <summary>Published events are received in order, first attempt, and deleted once completed.</summary>
        [Fact(DisplayName = "Published events are received in order and deleted once completed")]
        public async Task PublishedEventsAreReceivedThenCompleted()
        {
            var inbox = fixture.CreateInbox();
            await inbox.PublishMessageAsync(new OutboxTestEvent("first"), CancellationToken.None);
            await inbox.PublishMessageAsync(new OutboxTestEvent("second"), CancellationToken.None);

            var rows = await fixture.ReadInboxRowsAsync();
            var received = new List<(string Payload, int Attempt, string Id)>();
            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                received.Add((((OutboxTestEvent)message.Message).Payload, message.Attempt, message.Id));
                await message.CompleteAsync(CancellationToken.None);
            }

            Assert.All(rows, row =>
            {
                Assert.Equal(EventType, row.MessageType);
                Assert.Equal(0, row.Attempts);
                Assert.Null(row.LeaseId);
                Assert.Null(row.LockedUntil);
            });
            Assert.Equal([("first", 1, rows[0].MessageId.ToString()), ("second", 1, rows[1].MessageId.ToString())], received);
            Assert.Empty(await fixture.ReadInboxRowsAsync());
        }

        /// <summary>A message retried later is hidden, with its error, until the retry delay has passed.</summary>
        [Fact(DisplayName = "A message retried later is hidden until the retry delay has passed")]
        public async Task RetriedMessageIsHiddenUntilTheDelayPasses()
        {
            var inbox = fixture.CreateInbox(new SqlServerInboxOptions { RetryDelay = TimeSpan.FromSeconds(2) });
            await inbox.PublishMessageAsync(new OutboxTestEvent("retried"), CancellationToken.None);

            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                await message.RetryLaterAsync(new TimeoutException("Dependency down."), CancellationToken.None);
            }

            var hidden = await ReceiveAllAsync(inbox);
            var peeked = Assert.Single((await inbox.PeekAsync(null, 10, CancellationToken.None)).Messages);
            await Task.Delay(TimeSpan.FromSeconds(3));
            var again = await ReceiveAllAsync(inbox);

            Assert.Empty(hidden);
            Assert.NotNull(peeked.VisibleAt);
            Assert.Equal(1, peeked.Attempt);
            Assert.Contains("Dependency down.", peeked.LastError, StringComparison.Ordinal);
            Assert.Equal([("retried", 2)], again);
        }

        /// <summary>Dead-lettering moves the message to the poison table, as stored, and deletes it from the inbox.</summary>
        [Fact(DisplayName = "Dead-lettering moves the message to the poison table and out of the inbox")]
        public async Task DeadLetterMovesToThePoisonTable()
        {
            var inbox = fixture.CreateInbox();
            await inbox.PublishMessageAsync(new OutboxTestEvent("invalid"), CancellationToken.None);
            var row = Assert.Single(await fixture.ReadInboxRowsAsync());

            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                await message.DeadLetterAsync(new PoisonMessageException("Quantity must be positive."), CancellationToken.None);
            }

            Assert.Empty(await fixture.ReadInboxRowsAsync());
            var poison = Assert.Single(await fixture.ReadPoisonRowsAsync());
            Assert.Equal(EventType, poison.MessageType);
            Assert.Equal(row.Payload, poison.Content);
            Assert.Contains("Quantity must be positive.", poison.Error, StringComparison.Ordinal);
            Assert.Equal($"{OutboxTestDbContext.Schema}.{ModelBuilderExtensions.DefaultInboxTableName}", poison.Source);
            Assert.Equal(row.MessageId.ToString(), poison.SourceMessageId);
            Assert.Equal(1, poison.Attempt);
            Assert.NotEqual(Guid.Empty, poison.Id);
        }

        /// <summary>A message whose lease was lost is not moved by its former reader: it stays in the inbox.</summary>
        [Fact(DisplayName = "Dead-lettering after the lease was lost moves nothing")]
        public async Task DeadLetterAfterTheLeaseWasLostMovesNothing()
        {
            var inbox = fixture.CreateInbox();
            await inbox.PublishMessageAsync(new OutboxTestEvent("taken over"), CancellationToken.None);

            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                // Another reader took the row over once the lease expired.
                _ = await fixture.ExecuteAsync($"UPDATE {SqlServerFixture.InboxTable} SET [LeaseId] = NEWID();");
                await message.DeadLetterAsync(new PoisonMessageException("x"), CancellationToken.None);
            }

            Assert.Single(await fixture.ReadInboxRowsAsync());
            Assert.Empty(await fixture.ReadPoisonRowsAsync());
        }

        /// <summary>A row whose type this process does not know stays in the inbox, hidden for a while, and is never dead-lettered.</summary>
        [Fact(DisplayName = "A row of an unknown type stays in the inbox and is retried")]
        public async Task UnknownTypeStaysAndIsRetried()
        {
            var inbox = fixture.CreateInbox(new SqlServerInboxOptions { UnknownTypeRetryDelay = TimeSpan.FromSeconds(1) });
            await InsertRowAsync("Newer.Contracts.OrderShipped, Newer.Contracts", "{\"Payload\":\"x\"}");

            var first = await ReceiveAllAsync(inbox);
            var row = Assert.Single(await fixture.ReadInboxRowsAsync());
            await Task.Delay(TimeSpan.FromSeconds(2));
            var second = await ReceiveAllAsync(inbox);

            Assert.Empty(first);
            Assert.Empty(second);
            Assert.Null(row.LeaseId);
            Assert.NotNull(row.LockedUntil);
            Assert.Equal(1, row.Attempts);
            Assert.Contains("unknown", row.LastError, StringComparison.Ordinal);
            Assert.Equal(2, Assert.Single(await fixture.ReadInboxRowsAsync()).Attempts); // received again, and kept
            Assert.Empty(await fixture.ReadPoisonRowsAsync());
        }

        /// <summary>A row that cannot be read - invalid JSON, or not a queued message - goes to the poison table as found.</summary>
        [Fact(DisplayName = "An unreadable row goes to the poison table as found")]
        public async Task UnreadableRowGoesToThePoisonTable()
        {
            var inbox = fixture.CreateInbox();
            await InsertRowAsync(EventType, "not json");
            await InsertRowAsync(JsonRoundTrip.TypeName(typeof(string)), "\"just a string\"");
            await inbox.PublishMessageAsync(new OutboxTestEvent("readable"), CancellationToken.None);

            var received = await ReceiveAllAsync(inbox);

            Assert.Equal([("readable", 1)], received);
            Assert.Empty(await fixture.ReadInboxRowsAsync());
            var poison = await fixture.ReadPoisonRowsAsync();
            Assert.Equal(2, poison.Count);
            Assert.Equal((EventType, "not json"), (poison[0].MessageType, poison[0].Content));
            Assert.Contains("JsonException", poison[0].Error, StringComparison.Ordinal);
            Assert.Equal("\"just a string\"", poison[1].Content);
            Assert.Contains("not a queued message", poison[1].Error, StringComparison.Ordinal);
        }

        /// <summary>Two receivers at once never get the same message, and together get them all.</summary>
        [Fact(DisplayName = "Two concurrent receivers never get the same message")]
        public async Task ConcurrentReceiversNeverShareAMessage()
        {
            var options = new SqlServerInboxOptions { ClaimBatchSize = 3 };
            var publisher = fixture.CreateInbox(options);
            for (var i = 0; i < 30; i++)
            {
                await publisher.PublishMessageAsync(new OutboxTestEvent($"m{i}"), CancellationToken.None);
            }

            var results = await Task.WhenAll(
                Task.Run(() => HandleAllAsync(fixture.CreateInbox(options))),
                Task.Run(() => HandleAllAsync(fixture.CreateInbox(options))));

            Assert.Empty(results[0].Intersect(results[1]));
            Assert.Equal(30, results[0].Count + results[1].Count);
            Assert.Empty(await fixture.ReadInboxRowsAsync());

            static async Task<List<string>> HandleAllAsync(SqlServerInbox<OutboxTestDbContext> inbox)
            {
                var handled = new List<string>();
                await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
                {
                    await Task.Delay(10);
                    handled.Add(((OutboxTestEvent)message.Message).Payload);
                    await message.CompleteAsync(CancellationToken.None);
                }

                return handled;
            }
        }

        /// <summary>A handler slower than the lease keeps its message: the lease is renewed, so another receiver does not get it.</summary>
        [Fact(DisplayName = "The lease of a message being handled is renewed")]
        public async Task LeaseOfAMessageBeingHandledIsRenewed()
        {
            var options = new SqlServerInboxOptions { LeaseDuration = TimeSpan.FromSeconds(2) };
            var inbox = fixture.CreateInbox(options);
            await inbox.PublishMessageAsync(new OutboxTestEvent("slow"), CancellationToken.None);

            List<(string, int)>? meanwhile = null;
            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                // Twice the lease: without renewal, another receiver would get the message.
                await Task.Delay(TimeSpan.FromSeconds(4));
                meanwhile = await ReceiveAllAsync(fixture.CreateInbox(options));
                await message.CompleteAsync(CancellationToken.None);
            }

            Assert.Empty(meanwhile!);
            Assert.Empty(await fixture.ReadInboxRowsAsync());
        }

        /// <summary>
        /// A message left unsettled when the next one is requested is readable again at once; messages
        /// leased but never handed out get their attempt back.
        /// </summary>
        [Fact(DisplayName = "Unsettled and unread messages are given back when the enumeration stops")]
        public async Task UnsettledMessagesAreGivenBack()
        {
            var inbox = fixture.CreateInbox();
            await inbox.PublishMessageAsync(new OutboxTestEvent("first"), CancellationToken.None);
            await inbox.PublishMessageAsync(new OutboxTestEvent("second"), CancellationToken.None);

            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                Assert.Equal("first", ((OutboxTestEvent)message.Message).Payload);
                break;
            }

            var rows = await fixture.ReadInboxRowsAsync();
            var again = await ReceiveAllAsync(inbox);

            Assert.All(rows, row => Assert.Null(row.LeaseId));
            Assert.Equal([1, 0], rows.Select(x => x.Attempts));
            Assert.Equal([("first", 2), ("second", 1)], again);
        }

        /// <summary>A message given back can no longer be settled by its former reader.</summary>
        [Fact(DisplayName = "A message given back can no longer be settled")]
        public async Task MessageGivenBackCannotBeSettled()
        {
            var inbox = fixture.CreateInbox();
            await inbox.PublishMessageAsync(new OutboxTestEvent("given back"), CancellationToken.None);

            InboxMessage? kept = null;
            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                kept = message;
            }

            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => kept!.CompleteAsync(CancellationToken.None).AsTask());
            Assert.Single(await fixture.ReadInboxRowsAsync());
        }

        /// <summary>Reading all messages completes each one once the next is requested.</summary>
        [Fact(DisplayName = "Reading all messages removes each one once the next is requested")]
        public async Task ReadAllMessagesRemovesEachOne()
        {
            var inbox = fixture.CreateInbox();
            await inbox.PublishMessageAsync(new OutboxTestEvent("first"), CancellationToken.None);
            await inbox.PublishMessageAsync(new OutboxTestEvent("second"), CancellationToken.None);

            var read = new List<string>();
            await foreach (var message in inbox.ReadAllMessagesAsync(CancellationToken.None))
            {
                read.Add(((OutboxTestEvent)message).Payload);
            }

            Assert.Equal(["first", "second"], read);
            Assert.Empty(await fixture.ReadInboxRowsAsync());
        }

        /// <summary>An event that does not round-trip is invalid for the inbox, and publishing it throws, storing nothing.</summary>
        [Fact(DisplayName = "An event that does not round-trip is rejected by the inbox")]
        public async Task EventThatDoesNotRoundTripIsRejected()
        {
            var inbox = fixture.CreateInbox();
            var lossy = RoundTripTests.LossyEvent.With("secret");

            var validation = inbox.Validate(lossy);
            _ = await Assert.ThrowsAsync<InvalidIntegrationEventException>(() => inbox.PublishMessageAsync(lossy, CancellationToken.None).AsTask());

            Assert.False(validation.IsValid);
            Assert.True(inbox.Validate(new OutboxTestEvent("fine")).IsValid);
            Assert.Empty(await fixture.ReadInboxRowsAsync());
        }

        /// <summary>
        /// A queued message that is not an integration event is stored and read back like one: the
        /// inbox carries any <see cref="IQueuedMessage"/>.
        /// </summary>
        [Fact(DisplayName = "The inbox stores and reads back a queued message that is not an integration event")]
        public async Task OtherKindOfMessageRoundTrips()
        {
            var inbox = fixture.CreateInbox();
            await inbox.PublishMessageAsync(new OtherKindOfMessage("internal"), CancellationToken.None);

            var read = new List<IQueuedMessage>();
            await foreach (var message in inbox.ReadAllMessagesAsync(CancellationToken.None))
            {
                read.Add(message);
            }

            Assert.Equal("internal", Assert.IsType<OtherKindOfMessage>(Assert.Single(read)).Payload);
            Assert.Empty(await fixture.ReadInboxRowsAsync());
            Assert.Empty(await fixture.ReadPoisonRowsAsync());
        }

        /// <summary>
        /// A queued message of another kind that does not round-trip is rejected with an
        /// <see cref="ArgumentException"/> (an <see cref="InvalidIntegrationEventException"/> is for
        /// integration events), storing nothing.
        /// </summary>
        [Fact(DisplayName = "A queued message of another kind that does not round-trip is rejected by the inbox")]
        public async Task OtherKindOfMessageThatDoesNotRoundTripIsRejected()
        {
            var inbox = fixture.CreateInbox();

            var exception = await Assert.ThrowsAsync<ArgumentException>(() => inbox.PublishMessageAsync(LossyMessage.With("secret"), CancellationToken.None).AsTask());

            Assert.Contains(typeof(LossyMessage).FullName!, exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret", exception.Message, StringComparison.Ordinal);
            Assert.Empty(await fixture.ReadInboxRowsAsync());
        }

        /// <summary>The monitor counts, pages in order and gives the inbox's key figures.</summary>
        [Fact(DisplayName = "The inbox monitor counts, pages and gives statistics")]
        public async Task MonitorCountsPagesAndGivesStatistics()
        {
            var inbox = fixture.CreateInbox();
            for (var i = 0; i < 3; i++)
            {
                await inbox.PublishMessageAsync(new OutboxTestEvent($"m{i}"), CancellationToken.None);
            }

            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                await message.RetryLaterAsync(new InvalidOperationException("Failed."), CancellationToken.None);
                break;
            }

            var first = await inbox.PeekAsync(null, 2, CancellationToken.None);
            var second = await inbox.PeekAsync(first.NextCursor, 2, CancellationToken.None);
            var statistics = await inbox.GetStatisticsAsync(CancellationToken.None);

            Assert.Equal(QueueMonitorCapabilities.All, inbox.Capabilities);
            Assert.Equal(3, await inbox.CountAsync(CancellationToken.None));
            Assert.Equal(2, first.Messages.Count);
            Assert.Contains("m0", first.Messages[0].Content, StringComparison.Ordinal);
            Assert.NotNull(first.Messages[0].VisibleAt);
            Assert.Null(first.Messages[1].VisibleAt);
            Assert.Contains("m2", Assert.Single(second.Messages).Content, StringComparison.Ordinal);
            Assert.Null(second.NextCursor);
            Assert.Equal(3, statistics.Count);
            Assert.True(statistics.IsExactCount);
            Assert.Equal(1, statistics.Waiting);
            Assert.Equal(1, statistics.MaxAttempt);
            Assert.NotNull(statistics.OldestEnqueuedAt);
            _ = await Assert.ThrowsAsync<ArgumentException>(() => inbox.PeekAsync("not-a-cursor", 2, CancellationToken.None).AsTask());
        }

        /// <summary>
        /// Abandoning moves a message to the poison table, including one waiting for a retry, but
        /// refuses one being handled; unknown ids are not found.
        /// </summary>
        [Fact(DisplayName = "Abandoning moves a message to the poison table, unless it is being handled")]
        public async Task AbandonMovesUnlessBeingHandled()
        {
            var inbox = fixture.CreateInbox();
            await inbox.PublishMessageAsync(new OutboxTestEvent("handled"), CancellationToken.None);
            await inbox.PublishMessageAsync(new OutboxTestEvent("abandoned"), CancellationToken.None);
            var ids = (await inbox.PeekAsync(null, 10, CancellationToken.None)).Messages.Select(x => x.Id).ToList();

            var whileHandled = true;
            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                whileHandled = await inbox.AbandonAsync(message.Id, "operator", CancellationToken.None);
                await message.CompleteAsync(CancellationToken.None);
                break;
            }

            var abandoned = await inbox.AbandonAsync(ids[1], "operator", CancellationToken.None);
            var again = await inbox.AbandonAsync(ids[1], "operator", CancellationToken.None);

            Assert.False(whileHandled);
            Assert.True(abandoned);
            Assert.False(again);
            Assert.False(await inbox.AbandonAsync("not-a-guid", "operator", CancellationToken.None));
            Assert.Empty(await fixture.ReadInboxRowsAsync());
            var poison = Assert.Single(await fixture.ReadPoisonRowsAsync());
            Assert.Contains("abandoned", poison.Content, StringComparison.Ordinal);
            Assert.Contains("Abandoned from the inbox monitor: operator", poison.Error, StringComparison.Ordinal);
            Assert.Equal(ids[1], poison.SourceMessageId);
        }

        /// <summary>A message waiting for a retry can be abandoned.</summary>
        [Fact(DisplayName = "A message waiting for a retry can be abandoned")]
        public async Task MessageWaitingForARetryCanBeAbandoned()
        {
            var inbox = fixture.CreateInbox();
            await inbox.PublishMessageAsync(new OutboxTestEvent("waiting"), CancellationToken.None);
            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                await message.RetryLaterAsync(new InvalidOperationException("Failed."), CancellationToken.None);
            }

            var id = Assert.Single((await inbox.PeekAsync(null, 10, CancellationToken.None)).Messages).Id;

            Assert.True(await inbox.AbandonAsync(id, "operator", CancellationToken.None));
            Assert.Equal(1, Assert.Single(await fixture.ReadPoisonRowsAsync()).Attempt);
        }

        /// <summary>A poison message requeued goes back to the inbox, and is received again.</summary>
        [Fact(DisplayName = "A poison message requeued goes back to the inbox")]
        public async Task PoisonMessageRequeuedGoesBackToTheInbox()
        {
            var inbox = fixture.CreateInbox();
            var poison = fixture.CreatePoisonQueue();
            await inbox.PublishMessageAsync(new OutboxTestEvent("requeued"), CancellationToken.None);
            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                await message.DeadLetterAsync(new PoisonMessageException("Fixed since."), CancellationToken.None);
            }

            var id = Assert.Single((await poison.PeekAsync(null, 10, CancellationToken.None)).Messages).Id;
            var result = await poison.RequeueAsync(id, inbox, CancellationToken.None);
            var received = await ReceiveAllAsync(inbox);

            Assert.Equal(RequeueResult.Requeued, result);
            Assert.Equal(0, await poison.CountAsync(CancellationToken.None));
            Assert.Equal([("requeued", 1)], received);
        }

        /// <summary>A queued message of another kind than an integration event.</summary>
        /// <param name="Payload">Its content.</param>
        public sealed record OtherKindOfMessage(string Payload) : IQueuedMessage;

        /// <summary>A queued message of another kind whose <see cref="Secret"/> has a private setter: written to JSON, but not read back.</summary>
        public sealed class LossyMessage : IQueuedMessage
        {
            /// <summary>A value the serializer writes but cannot set back.</summary>
            public string? Secret { get; private set; }

            /// <summary>Creates the message with <paramref name="secret"/>.</summary>
            /// <param name="secret">The value lost on the way back.</param>
            /// <returns>The message.</returns>
            public static LossyMessage With(string secret) => new() { Secret = secret };
        }

        private static async Task<List<(string Payload, int Attempt)>> ReceiveAllAsync(IInboxReader inbox)
        {
            var received = new List<(string, int)>();
            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                received.Add((((OutboxTestEvent)message.Message).Payload, message.Attempt));
                await message.CompleteAsync(CancellationToken.None);
            }

            return received;
        }

        private Task<int> InsertRowAsync(string messageType, string payload)
            => fixture.ExecuteAsync(
                $"INSERT INTO {SqlServerFixture.InboxTable} ([MessageId], [MessageType], [Payload], [Attempts]) VALUES (NEWID(), N'{Literal(messageType)}', N'{Literal(payload)}', 0);");

        // A string literal's content, for raw SQL whose braces EF Core reads as parameter placeholders.
        private static string Literal(string value)
            => value.Replace("'", "''", StringComparison.Ordinal).Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);
    }
}
