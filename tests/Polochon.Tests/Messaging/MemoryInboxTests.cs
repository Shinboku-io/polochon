using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Messaging;
using Polochon.Tests.Domain;
using Xunit;

namespace Polochon.Tests.Messaging
{
    /// <summary>
    /// Tests for <see cref="MemoryInbox"/>: settlement (complete, dead-letter, retry later after
    /// 30 minutes), messages left unsettled, and its monitor, which sees waiting messages too.
    /// </summary>
    public sealed class MemoryInboxTests
    {
        private readonly FakeTimeProvider time = new();
        private readonly MemoryErrorQueue errorQueue = new(NullLogger<MemoryErrorQueue>.Instance);

        /// <summary>The in-memory inbox keeps the event itself: every event is valid for it.</summary>
        [Fact(DisplayName = "Every event is valid for the in-memory inbox")]
        public void EveryEventIsValid()
            => Assert.True(CreateInbox().Validate(new TestIntegrationEvent("anything")).IsValid);

        /// <summary>A completed message is removed.</summary>
        [Fact(DisplayName = "A completed inbox message is removed")]
        public async Task CompletedMessageIsRemoved()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("done"), CancellationToken.None);

            await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                Assert.Equal(1, received.Attempt);
                await received.CompleteAsync(CancellationToken.None);
            }

            Assert.Equal(0, await inbox.CountAsync(CancellationToken.None));
        }

        /// <summary>
        /// A message whose handling failed goes to the end of the queue, unreadable for 30 minutes
        /// by default - but still visible to the monitor, with the reason.
        /// </summary>
        [Fact(DisplayName = "A message retried later is hidden for 30 minutes, but the monitor still sees it")]
        public async Task RetriedMessageIsHiddenForThirtyMinutes()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("failing"), CancellationToken.None);

            await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                await received.RetryLaterAsync(new InvalidOperationException("Downstream unavailable."), CancellationToken.None);
            }

            time.Advance(TimeSpan.FromMinutes(29));
            Assert.Empty(await ReceiveAllAsync(inbox));

            var monitored = Assert.Single((await inbox.PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.Equal(time.GetUtcNow() + TimeSpan.FromMinutes(1), monitored.VisibleAt);
            Assert.Contains("Downstream unavailable.", monitored.LastError, StringComparison.Ordinal);

            time.Advance(TimeSpan.FromMinutes(1));
            var again = Assert.Single(await ReceiveAllAsync(inbox));
            Assert.Equal(2, again.Attempt);
            Assert.Empty(errorQueue.Failures);
        }

        /// <summary>The retry delay is configurable.</summary>
        [Fact(DisplayName = "The inbox retry delay is configurable")]
        public async Task RetryDelayIsConfigurable()
        {
            var inbox = new MemoryInbox(errorQueue, new MemoryMessagingOptions { InboxRetryDelay = TimeSpan.FromMinutes(1) }, timeProvider: time);
            await inbox.PublishMessageAsync(new TestIntegrationEvent("soon"), CancellationToken.None);
            await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                await received.RetryLaterAsync(new InvalidOperationException("x"), CancellationToken.None);
            }

            time.Advance(TimeSpan.FromMinutes(1));

            Assert.Single(await ReceiveAllAsync(inbox));
        }

        /// <summary>A dead-lettered message is written to the error queue, then removed.</summary>
        [Fact(DisplayName = "A dead-lettered message goes to the error queue, then is removed")]
        public async Task DeadLetteredMessageGoesToErrorQueue()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("invalid"), CancellationToken.None);

            await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                await received.DeadLetterAsync(new PoisonMessageException("Quantity must be positive."), CancellationToken.None);
            }

            Assert.Equal("invalid", ((TestIntegrationEvent)Assert.Single(errorQueue.Failures).Message).Payload);
            Assert.Equal(0, await inbox.CountAsync(CancellationToken.None));
        }

        /// <summary>When the error queue fails, a dead-lettered message stays in the inbox, readable at once.</summary>
        [Fact(DisplayName = "A dead-lettered message stays in the inbox when the error queue fails")]
        public async Task DeadLetteredMessageStaysWhenErrorQueueFails()
        {
            var inbox = new MemoryInbox(new FailingErrorQueue(), new MemoryMessagingOptions(), timeProvider: time);
            await inbox.PublishMessageAsync(new TestIntegrationEvent("invalid"), CancellationToken.None);

            await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                _ = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => received.DeadLetterAsync(new PoisonMessageException("x"), CancellationToken.None).AsTask());
            }

            Assert.Single(await ReceiveAllAsync(inbox));
        }

        /// <summary>A message never settled is readable again at once.</summary>
        [Fact(DisplayName = "An unsettled inbox message is readable again at once")]
        public async Task UnsettledMessageIsReadableAgain()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("forgotten"), CancellationToken.None);

            _ = await ReceiveAllAsync(inbox);

            Assert.Equal(2, Assert.Single(await ReceiveAllAsync(inbox)).Attempt);
        }

        /// <summary><see cref="IInboxReader.ReadAllMessagesAsync"/> removes a message once the next is requested, and keeps it if the loop throws.</summary>
        [Fact(DisplayName = "ReadAllMessagesAsync removes a message once the next is requested, and keeps it if the loop throws")]
        public async Task ReadAllMessagesAsyncRemovesOnNext()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("first"), CancellationToken.None);
            await inbox.PublishMessageAsync(new TestIntegrationEvent("second"), CancellationToken.None);

            _ = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var message in inbox.ReadAllMessagesAsync(CancellationToken.None))
                {
                    if (((TestIntegrationEvent)message).Payload == "second")
                    {
                        throw new InvalidOperationException("Handler failed.");
                    }
                }
            });

            var left = Assert.Single((await inbox.PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.Contains("second", left.Content, StringComparison.Ordinal);
        }

        /// <summary>Abandoning from the monitor moves the message to the error queue, waiting or not.</summary>
        [Fact(DisplayName = "Abandoning an inbox message moves it to the error queue, even while it waits for a retry")]
        public async Task AbandonMovesWaitingMessageToErrorQueue()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("hopeless"), CancellationToken.None);
            await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                await received.RetryLaterAsync(new InvalidOperationException("x"), CancellationToken.None);
            }

            var id = (await inbox.PeekAsync(null, 10, CancellationToken.None)).Messages[0].Id;
            Assert.True(await inbox.AbandonAsync(id, "obsolete event", CancellationToken.None));

            Assert.Contains("obsolete event", Assert.Single(errorQueue.Failures).Exception.Message, StringComparison.Ordinal);
            Assert.Equal(0, await inbox.CountAsync(CancellationToken.None));
        }

        /// <summary>Invalid options are refused.</summary>
        [Fact(DisplayName = "Invalid in-memory messaging options are rejected")]
        public void InvalidOptionsAreRejected()
        {
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryInbox(errorQueue, new MemoryMessagingOptions { InboxRetryDelay = TimeSpan.Zero }));
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryOutbox(errorQueue, new MemoryMessagingOptions { LeaseDuration = TimeSpan.Zero }));
        }

        private static async Task<List<InboxMessage>> ReceiveAllAsync(MemoryInbox inbox)
        {
            var result = new List<InboxMessage>();
            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                result.Add(message);
            }

            return result;
        }

        private MemoryInbox CreateInbox() => new(errorQueue, new MemoryMessagingOptions(), timeProvider: time);

        /// <summary>An error queue that is always down.</summary>
        private sealed class FailingErrorQueue : IErrorQueue
        {
            public ValueTask PublishFailedMessageAsync(IIntegrationEvent message, Exception exception, CancellationToken cancellationToken)
                => throw new InvalidOperationException("Error queue down.");

            public ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
                => throw new InvalidOperationException("Error queue down.");
        }
    }
}
