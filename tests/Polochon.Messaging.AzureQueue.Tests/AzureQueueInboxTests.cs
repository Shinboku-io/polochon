using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Messaging.AzureQueue.Tests.Testing;
using Xunit;

namespace Polochon.Messaging.AzureQueue.Tests
{
    /// <summary>
    /// Tests for <see cref="AzureQueueInbox"/>, against a fake queue that models visibility
    /// timeouts and pop receipts: a message leaves the inbox queue only once its outcome is
    /// written, a valid message is never dead-lettered however often it is received, and an
    /// invalid one is written to the error queue before it is deleted.
    /// </summary>
    public sealed class AzureQueueInboxTests
    {
        private static readonly TimeSpan VisibilityTimeout = TimeSpan.FromSeconds(10);

        private readonly FakeTimeProvider time = new();
        private readonly FakeQueueClientProxyFactory factory;
        private readonly AzureQueuePoisonQueue errorQueue;
        private readonly PersistentInboxOptions options = new()
        {
            QueueEndpoint = "https://fake.queue.core.windows.net",
            InboxQueueName = "inbox",
            PoisonQueueName = "errors",
            VisibilityTimeout = VisibilityTimeout,
        };

        /// <summary>Creates the test's fake queues, on a fake clock.</summary>
        public AzureQueueInboxTests()
        {
            factory = new FakeQueueClientProxyFactory(time);
            errorQueue = new AzureQueuePoisonQueue(factory, options, NullLogger<AzureQueuePoisonQueue>.Instance);
        }

        private FakeQueueClientProxy InboxQueue => factory.GetProxy(options.InboxQueueName!);

        private FakeQueueClientProxy ErrorQueue => factory.GetProxy(options.PoisonQueueName!);

        /// <summary>A published message is read back as an equal event, and deleted once the reader moves on.</summary>
        [Fact(DisplayName = "ReadAllMessagesAsync round-trips a message and deletes it")]
        public async Task ReadAllMessagesAsyncRoundTripsAndDeletes()
        {
            var inbox = CreateInbox();
            var message = new TestIntegrationEvent("hello");
            await inbox.PublishMessageAsync(message, CancellationToken.None);

            var read = await ReadAllAsync(inbox);

            var readBack = Assert.IsType<TestIntegrationEvent>(Assert.Single(read));
            Assert.Equal("hello", readBack.Payload);
            Assert.Equal(message.Id, readBack.Id);
            Assert.Single(InboxQueue.DeletedMessageIds);
            Assert.Empty(InboxQueue.Remaining);
        }

        /// <summary>When the caller's loop throws, the message being handled stays in the queue.</summary>
        [Fact(DisplayName = "ReadAllMessagesAsync keeps the message when the caller's loop throws")]
        public async Task ReadAllMessagesAsyncKeepsMessageWhenLoopThrows()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("kept"), CancellationToken.None);

            _ = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in inbox.ReadAllMessagesAsync(CancellationToken.None))
                {
                    throw new InvalidOperationException("Handler failed.");
                }
            });

            Assert.Single(InboxQueue.Remaining);
            Assert.Empty(InboxQueue.DeletedMessageIds);
            Assert.Empty(ErrorQueue.SentMessages);
        }

        /// <summary>A completed message is deleted.</summary>
        [Fact(DisplayName = "A completed message is deleted from the queue")]
        public async Task CompletedMessageIsDeleted()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("done"), CancellationToken.None);

            await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                Assert.Equal(1, received.Attempt);
                await received.CompleteAsync(CancellationToken.None);
            }

            Assert.Empty(InboxQueue.Remaining);
            Assert.Equal(0, InboxQueue.RejectedReceipts);
        }

        /// <summary>
        /// A valid message abandoned on every attempt - its handler always fails - is received
        /// again and again, never deleted nor dead-lettered, whatever its dequeue count.
        /// </summary>
        [Fact(DisplayName = "A valid message that always fails stays in the queue after 10 attempts, never dead-lettered")]
        public async Task ValidMessageThatAlwaysFailsIsNeverDeadLettered()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("always-fails"), CancellationToken.None);

            for (var attempt = 1; attempt <= 10; attempt++)
            {
                var received = await ReceiveOneAsync(inbox);
                Assert.Equal(attempt, received.Attempt);
                await received.RetryLaterAsync(new InvalidOperationException("Handler failed."), CancellationToken.None);

                // Not received again before its retry delay expires.
                Assert.Empty(await ReceiveAllAsync(inbox));
                time.Advance(options.RetryDelay);
            }

            Assert.Equal([10L], InboxQueue.DequeueCounts);
            Assert.Empty(InboxQueue.DeletedMessageIds);
            Assert.Empty(ErrorQueue.SentMessages);
        }

        /// <summary>A message received many times is still handed out, with a warning instead of a rejection.</summary>
        [Fact(DisplayName = "A message over the warning threshold is handed out and logged, not rejected")]
        public async Task MessageOverWarningThresholdIsHandedOut()
        {
            var logger = new CapturingLogger<AzureQueueInbox>();
            var inbox = new AzureQueueInbox(factory, options, errorQueue, logger, time);
            InboxQueue.EnqueueRedelivered(Serialize(inbox, new TestIntegrationEvent("again")), options.DequeueCountWarningThreshold + 10);

            var received = await ReceiveOneAsync(inbox);
            await received.CompleteAsync(CancellationToken.None);

            Assert.Equal("again", Assert.IsType<TestIntegrationEvent>(received.Message).Payload);
            Assert.Empty(ErrorQueue.SentMessages);
            Assert.Contains(logger.Messages, x => x.Contains("received 15 times", StringComparison.Ordinal));
        }

        /// <summary>An invalid envelope is written to the error queue - content, reason, source queue, dequeue count - then deleted.</summary>
        [Fact(DisplayName = "An unreadable envelope is dead-lettered with its content and origin, then deleted")]
        public async Task UnreadableEnvelopeIsDeadLetteredThenDeleted()
        {
            var inbox = CreateInbox();
            InboxQueue.EnqueueRedelivered("this is not json", dequeueCount: 3);

            Assert.Empty(await ReceiveAllAsync(inbox));

            var error = ReadErrorEnvelope(Assert.Single(ErrorQueue.SentMessages));
            Assert.Equal("unknown", error.GetProperty("message-type").GetString());
            Assert.Equal("this is not json", error.GetProperty("payload").GetString());
            Assert.Equal(options.InboxQueueName, error.GetProperty("source-queue").GetString());
            Assert.Equal(3, error.GetProperty("dequeue-count").GetInt64());
            Assert.False(string.IsNullOrEmpty(error.GetProperty("error").GetString()));
            Assert.False(string.IsNullOrEmpty(error.GetProperty("source-message-id").GetString()));
            Assert.Empty(InboxQueue.Remaining);
        }

        /// <summary>
        /// An envelope naming a type this process does not know (e.g. sent by a newer version) is
        /// valid as far as it can tell: left in the queue and retried, never dead-lettered.
        /// </summary>
        [Fact(DisplayName = "A message of an unknown type is left in the queue and retried, not dead-lettered")]
        public async Task UnknownMessageTypeIsKeptAndRetried()
        {
            var logger = new CapturingLogger<AzureQueueInbox>();
            var inbox = new AzureQueueInbox(factory, options, errorQueue, logger, time);
            _ = await InboxQueue.SendMessageAsync("""{"message-type":"Some.Newer.Type, NoSuchAssembly","payload":"{}"}""", CancellationToken.None);

            Assert.Empty(await ReceiveAllAsync(inbox));
            time.Advance(VisibilityTimeout);
            Assert.Empty(await ReceiveAllAsync(inbox));

            Assert.Empty(ErrorQueue.SentMessages);
            Assert.Equal([2L], InboxQueue.DequeueCounts);
            Assert.Contains(logger.Messages, x => x.Contains("Some.Newer.Type", StringComparison.Ordinal));
        }

        /// <summary>An envelope naming a type that is not an integration event cannot be read: dead-lettered.</summary>
        [Fact(DisplayName = "A message whose type is not an integration event is dead-lettered")]
        public async Task NonIntegrationEventTypeIsDeadLettered()
        {
            var inbox = CreateInbox();
            var type = $"{typeof(Uri).FullName}, {typeof(Uri).Assembly.GetName().Name}";
            var body = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["message-type"] = type,
                ["payload"] = JsonSerializer.Serialize(new Uri("https://example.org")),
            });
            _ = await InboxQueue.SendMessageAsync(body, CancellationToken.None);

            Assert.Empty(await ReceiveAllAsync(inbox));

            var error = ReadErrorEnvelope(Assert.Single(ErrorQueue.SentMessages));
            Assert.Equal(type, error.GetProperty("message-type").GetString());
            Assert.Empty(InboxQueue.Remaining);
        }

        /// <summary>An unreadable envelope whose error-queue write fails stays in the inbox queue, and the failure surfaces.</summary>
        [Fact(DisplayName = "An unreadable envelope stays in the queue when the error queue fails, and the read throws")]
        public async Task UnreadableEnvelopeStaysWhenErrorQueueFails()
        {
            var inbox = CreateInbox();
            _ = await InboxQueue.SendMessageAsync("this is not json", CancellationToken.None);
            ErrorQueue.SendFailure = new InvalidOperationException("Error queue down.");

            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiveAllAsync(inbox));

            Assert.Equal("Error queue down.", thrown.Message);
            Assert.Equal(["this is not json"], InboxQueue.Remaining);
            Assert.Empty(InboxQueue.DeletedMessageIds);
        }

        /// <summary>A message dead-lettered by its handler is written to the error queue with its type and payload, then deleted.</summary>
        [Fact(DisplayName = "A dead-lettered message is written to the error queue, then deleted")]
        public async Task DeadLetteredMessageIsWrittenThenDeleted()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("invalid"), CancellationToken.None);

            var received = await ReceiveOneAsync(inbox);
            await received.DeadLetterAsync(new PoisonMessageException("Invalid quantity."), CancellationToken.None);

            var error = ReadErrorEnvelope(Assert.Single(ErrorQueue.SentMessages));
            Assert.Contains(nameof(TestIntegrationEvent), error.GetProperty("message-type").GetString(), StringComparison.Ordinal);
            Assert.Contains("invalid", error.GetProperty("payload").GetString(), StringComparison.Ordinal);
            Assert.Contains("Invalid quantity.", error.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.Empty(InboxQueue.Remaining);
        }

        /// <summary>When the error queue fails, dead-lettering throws and the message is not deleted.</summary>
        [Fact(DisplayName = "Dead-lettering throws and keeps the message when the error queue fails")]
        public async Task DeadLetteringKeepsMessageWhenErrorQueueFails()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("invalid"), CancellationToken.None);
            ErrorQueue.SendFailure = new InvalidOperationException("Error queue down.");

            await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                _ = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => received.DeadLetterAsync(new PoisonMessageException("Invalid."), CancellationToken.None).AsTask());
            }

            Assert.Single(InboxQueue.Remaining);
            Assert.Empty(InboxQueue.DeletedMessageIds);
        }

        /// <summary>A message handled for longer than the visibility timeout stays invisible to other readers, and its delete still succeeds.</summary>
        [Fact(DisplayName = "A long handling renews the visibility, so no other reader receives the message")]
        public async Task LongHandlingRenewsVisibility()
        {
            var inbox = CreateInbox();
            var otherReader = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("long"), CancellationToken.None);

            await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                // Three visibility timeouts, one renewal (every half timeout) at a time.
                for (var renewal = 1; renewal <= 6; renewal++)
                {
                    time.Advance(VisibilityTimeout / 2);
                    await WaitUntilAsync(() => InboxQueue.VisibilityUpdates >= renewal);
                    Assert.Empty(await ReceiveAllAsync(otherReader));
                }

                await received.CompleteAsync(CancellationToken.None);
            }

            Assert.Empty(InboxQueue.Remaining);
            Assert.Equal(0, InboxQueue.RejectedReceipts);
        }

        /// <summary>
        /// 32 messages handled one after the other over more than 2 minutes: each is handled once,
        /// and every delete uses a current pop receipt.
        /// </summary>
        [Fact(DisplayName = "32 messages handled over 2 minutes are each handled once, with no stale pop receipt")]
        public async Task ThirtyTwoMessagesOverTwoMinutes()
        {
            var inbox = CreateInbox();
            for (var i = 0; i < 32; i++)
            {
                await inbox.PublishMessageAsync(new TestIntegrationEvent($"m{i}"), CancellationToken.None);
            }

            var handled = new List<string>();
            await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                handled.Add(((TestIntegrationEvent)received.Message).Payload);

                // 4 seconds per message: more than 2 minutes in all, well past every other message's
                // first visibility timeout - so a batch received up front would have expired.
                time.Advance(TimeSpan.FromSeconds(4));
                await received.CompleteAsync(CancellationToken.None);
            }

            Assert.Equal(Enumerable.Range(0, 32).Select(i => $"m{i}"), handled);
            Assert.Equal(32, InboxQueue.DeletedMessageIds.Count);
            Assert.Equal(0, InboxQueue.RejectedReceipts);
            Assert.Empty(InboxQueue.Remaining);
        }

        /// <summary>A message never settled is left in the queue and received again once visible.</summary>
        [Fact(DisplayName = "An unsettled message is received again once its visibility timeout expires")]
        public async Task UnsettledMessageIsReceivedAgain()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("forgotten"), CancellationToken.None);

            _ = await ReceiveOneAsync(inbox);
            time.Advance(VisibilityTimeout);
            var again = await ReceiveOneAsync(inbox);

            Assert.Equal(2, again.Attempt);
            Assert.Empty(ErrorQueue.SentMessages);
        }

        /// <summary>The <see cref="IPoisonQueue"/> side writes the event's payload and the exception.</summary>
        [Fact(DisplayName = "PublishFailedMessageAsync writes the payload and the exception to the error queue")]
        public async Task PublishFailedMessageAsyncWritesToErrorQueue()
        {
            var inbox = CreateInbox();

            await errorQueue.PublishFailedMessageAsync(new TestIntegrationEvent("boom"), new InvalidOperationException("handler blew up"), CancellationToken.None);

            var sent = Assert.Single(ErrorQueue.SentMessages);
            Assert.Contains("boom", sent, StringComparison.Ordinal);
            Assert.Contains("handler blew up", sent, StringComparison.Ordinal);
        }

        /// <summary>The <see cref="IPoisonQueue"/> side throws when the error queue fails, instead of swallowing it.</summary>
        [Fact(DisplayName = "PublishFailedMessageAsync throws when the error queue fails")]
        public async Task PublishFailedMessageAsyncThrowsWhenErrorQueueFails()
        {
            var inbox = CreateInbox();
            ErrorQueue.SendFailure = new InvalidOperationException("Error queue down.");

            _ = await Assert.ThrowsAsync<InvalidOperationException>(
                () => errorQueue.PublishFailedMessageAsync(new TestIntegrationEvent("boom"), new InvalidOperationException("x"), CancellationToken.None).AsTask());
        }

        /// <summary>An unreadable message from another source is written with its origin.</summary>
        [Fact(DisplayName = "PublishUnreadableMessageAsync writes the content and origin to the error queue")]
        public async Task PublishUnreadableMessageAsyncWritesOrigin()
        {
            var inbox = CreateInbox();

            await errorQueue.PublishUnreadableMessageAsync(
                new UnreadableMessage("outbox:[orders].[OutboxMessages]", "42", "Gone.Type, Gone", "{}", 2),
                new InvalidOperationException("Unknown type."),
                CancellationToken.None);

            var error = ReadErrorEnvelope(Assert.Single(ErrorQueue.SentMessages));
            Assert.Equal("Gone.Type, Gone", error.GetProperty("message-type").GetString());
            Assert.Equal("{}", error.GetProperty("payload").GetString());
            Assert.Equal("outbox:[orders].[OutboxMessages]", error.GetProperty("source-queue").GetString());
            Assert.Equal("42", error.GetProperty("source-message-id").GetString());
            Assert.Equal(2, error.GetProperty("dequeue-count").GetInt64());
        }

        /// <summary>A message whose handling failed is hidden for the retry delay (30 minutes by default), then received again.</summary>
        [Fact(DisplayName = "A message retried later is hidden for the retry delay, then received again")]
        public async Task RetriedMessageIsHiddenForTheRetryDelay()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("later"), CancellationToken.None);

            var received = await ReceiveOneAsync(inbox);
            await received.RetryLaterAsync(new InvalidOperationException("Downstream unavailable."), CancellationToken.None);

            time.Advance(options.RetryDelay - TimeSpan.FromSeconds(1));
            Assert.Empty(await ReceiveAllAsync(inbox));
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(2, (await ReceiveOneAsync(inbox)).Attempt);
            Assert.Empty(ErrorQueue.SentMessages);
        }

        /// <summary>An event that round-trips through the inbox's kebab-case JSON is valid; one losing a value is not, and the path is named.</summary>
        [Fact(DisplayName = "Validate accepts an event that round-trips and names the path of one that does not")]
        public void ValidateChecksTheRoundTrip()
        {
            var inbox = CreateInbox();

            var valid = inbox.Validate(new TestIntegrationEvent("fine"));
            var invalid = inbox.Validate(LossyEvent.With("secret"));

            Assert.True(valid.IsValid);
            Assert.False(invalid.IsValid);
            Assert.Equal(["$.secret"], invalid.Paths);
            Assert.Null(invalid.Payload);
        }

        /// <summary>The inbox monitor is degraded: approximate count, first visible messages only, no paging.</summary>
        [Fact(DisplayName = "The inbox monitor counts and peeks the first visible messages, without paging")]
        public async Task InboxMonitorIsDegraded()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("visible"), CancellationToken.None);
            await inbox.PublishMessageAsync(new TestIntegrationEvent("waiting"), CancellationToken.None);
            await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                if (((TestIntegrationEvent)received.Message).Payload == "waiting")
                {
                    await received.RetryLaterAsync(new InvalidOperationException("x"), CancellationToken.None);
                }
            }

            time.Advance(VisibilityTimeout);
            var page = await inbox.PeekAsync(null, 10, CancellationToken.None);

            Assert.Equal(QueueMonitorCapabilities.None, inbox.Capabilities);
            Assert.Equal(2, await inbox.CountAsync(CancellationToken.None));
            var peeked = Assert.Single(page.Messages);
            Assert.Contains("visible", peeked.Content, StringComparison.Ordinal);
            Assert.Contains(nameof(TestIntegrationEvent), peeked.MessageType, StringComparison.Ordinal);
            Assert.Null(page.NextCursor);
            _ = await Assert.ThrowsAsync<ArgumentException>(() => inbox.PeekAsync("next", 10, CancellationToken.None).AsTask());
        }

        /// <summary>Abandoning a visible message writes it to the error queue, then deletes it; a hidden one cannot be reached.</summary>
        [Fact(DisplayName = "Abandoning a visible inbox message moves it to the error queue; a hidden one cannot be reached")]
        public async Task AbandonMovesVisibleMessageToErrorQueue()
        {
            var inbox = CreateInbox();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("give-up"), CancellationToken.None);
            await inbox.PublishMessageAsync(new TestIntegrationEvent("hidden"), CancellationToken.None);
            var ids = (await inbox.PeekAsync(null, 10, CancellationToken.None)).Messages.Select(x => x.Id).ToList();
            await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                if (((TestIntegrationEvent)received.Message).Payload == "hidden")
                {
                    await received.RetryLaterAsync(new InvalidOperationException("x"), CancellationToken.None);
                }
            }

            time.Advance(VisibilityTimeout);

            Assert.True(await inbox.AbandonAsync(ids[0], "obsolete event", CancellationToken.None));
            Assert.False(await inbox.AbandonAsync(ids[1], "obsolete event", CancellationToken.None));

            var error = ReadErrorEnvelope(Assert.Single(ErrorQueue.SentMessages));
            Assert.Contains("give-up", error.GetProperty("payload").GetString(), StringComparison.Ordinal);
            Assert.Contains("obsolete event", error.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.Contains("hidden", Assert.Single(InboxQueue.Remaining), StringComparison.Ordinal);
        }

        /// <summary>The error queue monitor is degraded too, and deletes a visible message.</summary>
        [Fact(DisplayName = "The error queue monitor counts, peeks and deletes visible messages")]
        public async Task ErrorQueueMonitorPeeksAndDeletes()
        {
            await errorQueue.PublishFailedMessageAsync(new TestIntegrationEvent("bad"), new PoisonMessageException("Invalid."), CancellationToken.None);

            var message = Assert.Single((await errorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages);

            Assert.Equal(QueueMonitorCapabilities.None, errorQueue.Capabilities);
            Assert.Equal(1, await errorQueue.CountAsync(CancellationToken.None));
            Assert.Contains("bad", message.Content, StringComparison.Ordinal);
            Assert.Contains("Invalid.", message.LastError, StringComparison.Ordinal);
            Assert.True(await errorQueue.DeleteAsync(message.Id, CancellationToken.None));
            Assert.Empty(ErrorQueue.Remaining);
        }

        /// <summary>Requeueing rebuilds the failed event, writes it to the inbox, then deletes it from the error queue.</summary>
        [Fact(DisplayName = "Requeueing an error queue message writes its event to the inbox, then deletes it")]
        public async Task RequeueWritesEventThenDeletes()
        {
            var original = new TestIntegrationEvent("again");
            await errorQueue.PublishFailedMessageAsync(original, new InvalidOperationException("handler bug"), CancellationToken.None);
            var id = Assert.Single((await errorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages).Id;
            var inbox = new RecordingInboxWriter();

            var result = await errorQueue.RequeueAsync(id, inbox, CancellationToken.None);

            // Compared like a delivered event: the queue's dates keep 6 fractional digits of the 7.
            var requeued = Assert.IsType<TestIntegrationEvent>(Assert.Single(inbox.Received));
            Assert.Equal(RequeueResult.Requeued, result);
            Assert.Equal(original.Payload, requeued.Payload);
            Assert.Equal(original.Id, requeued.Id);
            Assert.Empty(ErrorQueue.Remaining);
            Assert.Equal(RequeueResult.NotFound, await errorQueue.RequeueAsync(id, inbox, CancellationToken.None));
        }

        /// <summary>A message the inbox rejects, or that holds no event, stays and is visible again at once.</summary>
        [Fact(DisplayName = "Requeueing keeps an unreadable message, or one the inbox rejects, visible in the error queue")]
        public async Task RequeueKeepsUnreadableOrRejectedMessages()
        {
            await errorQueue.PublishUnreadableMessageAsync(new UnreadableMessage("inbox", "42", "Gone.Type, Gone", "not json", 3), new InvalidOperationException("x"), CancellationToken.None);
            await errorQueue.PublishFailedMessageAsync(new TestIntegrationEvent("rejected"), new InvalidOperationException("x"), CancellationToken.None);
            var ids = (await errorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages.Select(x => x.Id).ToList();
            var inbox = new RecordingInboxWriter { Rejects = true };

            var unreadable = await errorQueue.RequeueAsync(ids[0], inbox, CancellationToken.None);
            var rejected = await errorQueue.RequeueAsync(ids[1], inbox, CancellationToken.None);

            Assert.Equal(RequeueOutcome.Unreadable, unreadable.Outcome);
            Assert.Equal(RequeueOutcome.RejectedByInbox, rejected.Outcome);
            Assert.Empty(inbox.Received);
            Assert.Equal(2, (await errorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages.Count);
        }

        /// <summary>Invalid options are refused.</summary>
        [Fact(DisplayName = "Invalid options are rejected")]
        public void InvalidOptionsAreRejected()
        {
            var badThreshold = new PersistentInboxOptions { QueueEndpoint = "e", InboxQueueName = "q", DequeueCountWarningThreshold = 0 };
            var badVisibility = new PersistentInboxOptions { QueueEndpoint = "e", InboxQueueName = "q", VisibilityTimeout = TimeSpan.Zero };

            _ = Assert.Throws<ArgumentOutOfRangeException>(() => new AzureQueueInbox(factory, badThreshold, errorQueue, NullLogger<AzureQueueInbox>.Instance));
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => new AzureQueueInbox(factory, badVisibility, errorQueue, NullLogger<AzureQueueInbox>.Instance));
            _ = Assert.Throws<ArgumentNullException>(() => new AzureQueueInbox(factory, null!, errorQueue, NullLogger<AzureQueueInbox>.Instance));
        }

        /// <summary>Defaults: a 1 minute visibility timeout, and a warning above 5 receptions.</summary>
        [Fact(DisplayName = "Options default to a 1 minute visibility timeout and a warning threshold of 5")]
        public void OptionsDefaults()
        {
            var defaults = new PersistentInboxOptions { QueueEndpoint = "e", InboxQueueName = "q" };

            Assert.Equal(TimeSpan.FromMinutes(1), defaults.VisibilityTimeout);
            Assert.Equal(5, defaults.DequeueCountWarningThreshold);
            Assert.Equal(TimeSpan.FromMinutes(30), defaults.RetryDelay);
            Assert.False(defaults.IncludePayloadInValidationErrors);
        }

        private static async Task<List<IIntegrationEvent>> ReadAllAsync(AzureQueueInbox inbox)
        {
            var result = new List<IIntegrationEvent>();
            await foreach (var message in inbox.ReadAllMessagesAsync(CancellationToken.None))
            {
                result.Add(message);
            }

            return result;
        }

        /// <summary>Receives every visible message, leaving each unsettled.</summary>
        private static async Task<List<InboxMessage>> ReceiveAllAsync(AzureQueueInbox inbox)
        {
            var result = new List<InboxMessage>();
            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                result.Add(message);
            }

            return result;
        }

        /// <summary>Receives the one visible message, leaving it unsettled.</summary>
        private static async Task<InboxMessage> ReceiveOneAsync(AzureQueueInbox inbox)
            => Assert.Single(await ReceiveAllAsync(inbox));

        private static JsonElement ReadErrorEnvelope(string text) => JsonDocument.Parse(text).RootElement;

        private static string Serialize(AzureQueueInbox inbox, IIntegrationEvent message)
        {
            var queue = new FakeQueueClientProxyFactory();
            var scratch = new PersistentInboxOptions { QueueEndpoint = "e", InboxQueueName = "scratch", PoisonQueueName = "scratch-poison" };
            var serializer = new AzureQueueInbox(queue, scratch, new AzureQueuePoisonQueue(queue, scratch, NullLogger<AzureQueuePoisonQueue>.Instance), NullLogger<AzureQueueInbox>.Instance);
            serializer.PublishMessageAsync(message, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            return queue.GetProxy("scratch").SentMessages[0];
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the visibility renewal.");
                await Task.Delay(5);
            }
        }

        private AzureQueueInbox CreateInbox() => new(factory, options, errorQueue, NullLogger<AzureQueueInbox>.Instance, time);

        /// <summary>An event whose <see cref="Secret"/> has a private setter: written to JSON, but not read back.</summary>
        public sealed class LossyEvent : IIntegrationEvent
        {
            /// <inheritdoc/>
            public Guid Id { get; init; } = Guid.NewGuid();

            /// <inheritdoc/>
            public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;

            /// <summary>A value the serializer writes but cannot set back.</summary>
            public string? Secret { get; private set; }

            /// <summary>Creates the event with <paramref name="secret"/>.</summary>
            public static LossyEvent With(string secret) => new() { Secret = secret };
        }

        /// <summary>Stands in for a module's inbox: records the events written, or rejects them all.</summary>
        private sealed class RecordingInboxWriter : IInboxWriter
        {
            public bool Rejects { get; init; }

            public List<IIntegrationEvent> Received { get; } = [];

            public ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
            {
                Received.Add(message);
                return ValueTask.CompletedTask;
            }

            public MessageValidation Validate(IIntegrationEvent message)
                => Rejects ? MessageValidation.Invalid("Older version of the event type.") : MessageValidation.Valid;
        }

        /// <summary>The integration event these tests send.</summary>
        public sealed record TestIntegrationEvent : IIntegrationEvent
        {
            /// <summary>Creates the event with <paramref name="payload"/>.</summary>
            public TestIntegrationEvent(string payload)
            {
                Payload = payload;
            }

            /// <summary>An arbitrary marker value.</summary>
            public string Payload { get; init; }

            /// <inheritdoc/>
            public Guid Id { get; init; } = Guid.NewGuid();

            /// <inheritdoc/>
            public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
        }
    }
}
