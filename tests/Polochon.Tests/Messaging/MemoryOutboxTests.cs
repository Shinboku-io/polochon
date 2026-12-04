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
    /// Tests for <see cref="MemoryOutbox"/>: read and lease, complete, retry later (end of queue,
    /// after a delay, for the remaining destinations), and its monitor.
    /// </summary>
    public sealed class MemoryOutboxTests
    {
        private readonly FakeTimeProvider time = new();

        /// <summary>Reading an empty outbox yields nothing, and does not hang.</summary>
        [Fact(DisplayName = "Reading an empty outbox yields nothing")]
        public async Task ReadingEmptyOutboxYieldsNothing()
            => Assert.Empty(await ReadAndCompleteAsync(CreateOutbox()));

        /// <summary>The in-memory outbox keeps the event itself: every event is valid for it.</summary>
        [Fact(DisplayName = "Every event is valid for the in-memory outbox")]
        public void EveryEventIsValid()
            => Assert.True(CreateOutbox().Validate(new TestIntegrationEvent("anything")).IsValid);

        /// <summary>A message is read as a first attempt not yet dispatched, then removed once completed.</summary>
        [Fact(DisplayName = "A completed message is removed from the outbox")]
        public async Task CompletedMessageIsRemoved()
        {
            var outbox = CreateOutbox();
            var message = new TestIntegrationEvent("payload");
            await outbox.PublishMessageAsync(message, CancellationToken.None);

            var pending = Assert.Single(await ReadAndCompleteAsync(outbox));

            Assert.Same(message, pending.Message);
            Assert.Equal(1, pending.Attempt);
            Assert.Null(pending.Destinations);
            Assert.Empty(await ReadAndCompleteAsync(outbox));
            Assert.Equal(0, await outbox.CountAsync(CancellationToken.None));
        }

        /// <summary>Messages are read in publish order.</summary>
        [Fact(DisplayName = "Messages are read in publish order")]
        public async Task MessagesAreReadInPublishOrder()
        {
            var outbox = CreateOutbox();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("first"), CancellationToken.None);
            await outbox.PublishMessageAsync(new TestIntegrationEvent("second"), CancellationToken.None);

            var read = await ReadAndCompleteAsync(outbox);

            Assert.Equal(["first", "second"], read.Select(Payload));
            Assert.NotEqual(read[0].MessageId, read[1].MessageId);
        }

        /// <summary>
        /// A message retried later goes to the end of the queue, is not readable before its delay,
        /// then comes back with the same id, its next attempt and its remaining destinations.
        /// </summary>
        [Fact(DisplayName = "A message retried later comes back after its delay, at the end of the queue, for its remaining destinations")]
        public async Task RetriedMessageComesBackAfterItsDelay()
        {
            var outbox = CreateOutbox();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("retried"), CancellationToken.None);
            await outbox.PublishMessageAsync(new TestIntegrationEvent("other"), CancellationToken.None);

            OutboxMessage? first = null;
            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                if (Payload(pending) == "retried")
                {
                    first = pending;
                    await outbox.RetryLaterAsync(pending, TimeSpan.FromMinutes(5), ["billing"], CancellationToken.None);
                }
            }

            // "other" was neither completed nor retried: released, readable at once.
            Assert.Equal(["other"], (await ReadAndCompleteAsync(outbox)).Select(Payload));
            time.Advance(TimeSpan.FromMinutes(4));
            Assert.Empty(await ReadAndCompleteAsync(outbox));

            time.Advance(TimeSpan.FromMinutes(1));
            var retried = Assert.Single(await ReadAndCompleteAsync(outbox));
            Assert.Equal(first!.MessageId, retried.MessageId);
            Assert.Equal(2, retried.Attempt);
            Assert.Equal(["billing"], retried.Destinations);
        }

        /// <summary>A read only returns what was queued when it started: a message retried at once waits for the next read.</summary>
        [Fact(DisplayName = "A message retried without delay is not read again in the same pass")]
        public async Task RetriedMessageIsNotReadAgainInTheSamePass()
        {
            var outbox = CreateOutbox();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("again"), CancellationToken.None);

            var reads = 0;
            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                reads++;
                await outbox.RetryLaterAsync(pending, TimeSpan.Zero, ["billing"], CancellationToken.None);
            }

            Assert.Equal(1, reads);
            Assert.Single(await ReadAndCompleteAsync(outbox));
        }

        /// <summary>A message that keeps failing is never dropped.</summary>
        [Fact(DisplayName = "A message retried 20 times is still in the outbox")]
        public async Task MessageRetriedManyTimesIsKept()
        {
            var outbox = CreateOutbox();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("stubborn"), CancellationToken.None);

            for (var attempt = 1; attempt <= 20; attempt++)
            {
                await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
                {
                    Assert.Equal(attempt, pending.Attempt);
                    await outbox.RetryLaterAsync(pending, TimeSpan.Zero, ["billing"], CancellationToken.None);
                }
            }

            Assert.Equal(1, await outbox.CountAsync(CancellationToken.None));
        }

        /// <summary>The monitor sees every message in queue order, waiting ones included, page by page.</summary>
        [Fact(DisplayName = "The outbox monitor pages through every message, waiting ones included")]
        public async Task MonitorPagesThroughEveryMessage()
        {
            var outbox = CreateOutbox();
            for (var i = 0; i < 5; i++)
            {
                await outbox.PublishMessageAsync(new TestIntegrationEvent($"m{i}"), CancellationToken.None);
            }

            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                if (Payload(pending) == "m0")
                {
                    await outbox.RetryLaterAsync(pending, TimeSpan.FromMinutes(5), ["billing"], CancellationToken.None);
                }
            }

            var first = await outbox.PeekAsync(null, 3, CancellationToken.None);
            var second = await outbox.PeekAsync(first.NextCursor, 3, CancellationToken.None);

            Assert.Equal(QueueMonitorCapabilities.All, outbox.Capabilities);
            Assert.Equal(5, await outbox.CountAsync(CancellationToken.None));
            Assert.Equal(3, first.Messages.Count);
            Assert.NotNull(first.NextCursor);
            Assert.Equal(2, second.Messages.Count);
            Assert.Null(second.NextCursor);
            var waiting = second.Messages[^1];
            Assert.Contains("m0", waiting.Content, StringComparison.Ordinal);
            Assert.Equal(time.GetUtcNow() + TimeSpan.FromMinutes(5), waiting.VisibleAt);
            Assert.Equal(["billing"], waiting.Destinations);
            Assert.Null(first.Messages[0].VisibleAt);
        }

        /// <summary>
        /// Abandoning from the monitor moves the message to the outbox's own error queue, with its
        /// remaining destinations, then removes it.
        /// </summary>
        [Fact(DisplayName = "Abandoning a message moves it to the outbox error queue, with its remaining destinations")]
        public async Task AbandonMovesToOutboxErrorQueue()
        {
            var outbox = CreateOutbox();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("give-up"), CancellationToken.None);
            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                await outbox.RetryLaterAsync(pending, TimeSpan.FromMinutes(5), ["billing"], CancellationToken.None);
            }

            var id = (await outbox.PeekAsync(null, 10, CancellationToken.None)).Messages[0].Id;

            Assert.Equal(AbandonOutcome.Abandoned, await outbox.AbandonAsync(id, "consumer retired", CancellationToken.None));
            Assert.Equal(AbandonOutcome.NotFound, await outbox.AbandonAsync(id, "again", CancellationToken.None));

            var failure = Assert.Single(outbox.Errors.Failures);
            Assert.Equal("give-up", ((TestIntegrationEvent)failure.Message).Payload);
            Assert.Equal(["billing"], failure.Destinations);
            Assert.Contains("consumer retired", failure.Exception.Message, StringComparison.Ordinal);
            Assert.Equal(0, await outbox.CountAsync(CancellationToken.None));
            var monitored = Assert.Single((await outbox.ErrorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.Equal(["billing"], monitored.Destinations);
        }

        /// <summary>A message the event bus is relaying right now is not abandoned.</summary>
        [Fact(DisplayName = "Abandoning a leased message leaves it in the outbox")]
        public async Task AbandonLeavesLeasedMessage()
        {
            var outbox = CreateOutbox();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("in-flight"), CancellationToken.None);
            var id = (await outbox.PeekAsync(null, 10, CancellationToken.None)).Messages[0].Id;

            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                Assert.Equal(AbandonOutcome.Leased, await outbox.AbandonAsync(id, "too late", CancellationToken.None));
                await outbox.CompleteAsync(pending, CancellationToken.None);
            }

            Assert.Empty(outbox.Errors.Failures);
        }

        /// <summary>
        /// A message requeued from the error queue goes back to the outbox, for its remaining
        /// destinations only, and leaves the error queue; a second requeue finds nothing.
        /// </summary>
        [Fact(DisplayName = "Requeueing from the outbox error queue puts the message back for its remaining destinations")]
        public async Task RequeuePutsMessageBackForRemainingDestinations()
        {
            var outbox = CreateOutbox();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("again"), CancellationToken.None);
            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                await outbox.DeadLetterAsync(pending, ["billing"], new InvalidOperationException("Gave up."), CancellationToken.None);
            }

            Assert.Equal(0, await outbox.CountAsync(CancellationToken.None));
            var id = (await outbox.ErrorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages[0].Id;

            Assert.Equal(RequeueOutcome.Requeued, (await outbox.ErrorQueue.RequeueAsync(id, CancellationToken.None)).Outcome);
            Assert.Equal(RequeueOutcome.NotFound, (await outbox.ErrorQueue.RequeueAsync(id, CancellationToken.None)).Outcome);

            Assert.Equal(0, await outbox.ErrorQueue.CountAsync(CancellationToken.None));
            var requeued = Assert.Single(await ReadAndCompleteAsync(outbox));
            Assert.Equal("again", Payload(requeued));
            Assert.Equal(["billing"], requeued.Destinations);
        }

        /// <summary>The event bus's dead-lettering settles the message: it is in the error queue, not the outbox.</summary>
        [Fact(DisplayName = "Dead-lettering a read message moves it to the outbox error queue")]
        public async Task DeadLetterMovesReadMessage()
        {
            var outbox = CreateOutbox();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("given-up"), CancellationToken.None);

            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                await outbox.DeadLetterAsync(pending, ["billing", "stock"], new InvalidOperationException("Gave up."), CancellationToken.None);
            }

            Assert.Equal(0, await outbox.CountAsync(CancellationToken.None));
            var failure = Assert.Single(outbox.Errors.Failures);
            Assert.Equal(["billing", "stock"], failure.Destinations);
            Assert.Equal("Gave up.", failure.Exception.Message);
        }

        /// <summary>The backlog and the retries are published on the module's meter.</summary>
        [Fact(DisplayName = "The outbox backlog is published as gauges")]
        public async Task BacklogIsPublishedAsGauges()
        {
            using var telemetry = new TestModuleTelemetry("outbox-gauges");
            var outbox = new MemoryOutbox(new MemoryMessagingOptions(), telemetry, time);
            await outbox.PublishMessageAsync(new TestIntegrationEvent("a"), CancellationToken.None);
            await outbox.PublishMessageAsync(new TestIntegrationEvent("b"), CancellationToken.None);
            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                await outbox.RetryLaterAsync(pending, TimeSpan.FromMinutes(1), ["billing"], CancellationToken.None);
            }

            time.Advance(TimeSpan.FromSeconds(10));
            var measurements = telemetry.Collect();

            Assert.Equal(2, measurements[MemoryQueue<object>.PendingMetric]);
            Assert.Equal(2, measurements[MemoryQueue<object>.WaitingMetric]);
            Assert.Equal(1, measurements[MemoryQueue<object>.MaxAttemptMetric]);
            Assert.Equal(10, measurements[MemoryQueue<object>.OldestAgeMetric]);
        }

        /// <summary>Settling a message read from another outbox is refused.</summary>
        [Fact(DisplayName = "Settling a message not read from this outbox throws")]
        public async Task SettlingForeignMessageThrows()
        {
            var foreign = new OutboxMessage(Guid.NewGuid(), new TestIntegrationEvent("x"), 1);

            _ = await Assert.ThrowsAsync<ArgumentException>(() => CreateOutbox().CompleteAsync(foreign, CancellationToken.None).AsTask());
        }

        private static string Payload(OutboxMessage message) => ((TestIntegrationEvent)message.Message).Payload;

        private static async Task<List<OutboxMessage>> ReadAndCompleteAsync(MemoryOutbox outbox)
        {
            var result = new List<OutboxMessage>();
            await foreach (var message in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                result.Add(message);
                await outbox.CompleteAsync(message, CancellationToken.None);
            }

            return result;
        }

        private MemoryOutbox CreateOutbox() => new(new MemoryMessagingOptions(), timeProvider: time);
    }
}
