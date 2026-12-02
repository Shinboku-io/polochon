using Polochon.Abstractions.Messaging;
using Polochon.Messaging;
using Polochon.Tests.Domain;
using Xunit;

namespace Polochon.Tests.Messaging
{
    /// <summary>
    /// Tests for <see cref="MemoryOutbox"/>: a non-durable, in-memory relay for integration events
    /// (see the remarks on <see cref="IOutbox"/>).
    /// </summary>
    public sealed class MemoryOutboxTests
    {
        /// <summary>Reading an empty outbox yields nothing, and does not hang.</summary>
        [Fact]
        public async Task ReadPendingMessagesAsync_WhenEmpty_YieldsNothing()
        {
            var outbox = new MemoryOutbox();

            var read = await ReadAsync(outbox);

            Assert.Empty(read);
        }

        /// <summary>A message is read once, wrapped as a first attempt with an id.</summary>
        [Fact]
        public async Task ReadPendingMessagesAsync_ReturnsPublishedMessage_AndRemovesIt()
        {
            var outbox = new MemoryOutbox();
            var message = new TestIntegrationEvent("payload");

            await outbox.PublishMessageAsync(message, CancellationToken.None);

            var pending = Assert.Single(await ReadAsync(outbox));
            Assert.Same(message, pending.Message);
            Assert.Equal(1, pending.Attempt);
            Assert.NotEqual(Guid.Empty, pending.MessageId);

            Assert.Empty(await ReadAsync(outbox));
        }

        /// <summary>Messages are read in the order they were published (FIFO), each with its own id.</summary>
        [Fact]
        public async Task ReadPendingMessagesAsync_ReturnsMessages_InPublishOrder()
        {
            var outbox = new MemoryOutbox();
            var first = new TestIntegrationEvent("first");
            var second = new TestIntegrationEvent("second");

            await outbox.PublishMessageAsync(first, CancellationToken.None);
            await outbox.PublishMessageAsync(second, CancellationToken.None);

            var read = await ReadAsync(outbox);

            Assert.Equal([first, second], read.Select(x => x.Message));
            Assert.NotEqual(read[0].MessageId, read[1].MessageId);
        }

        /// <summary>An abandoned message is queued again, same id, next attempt - retried by the next pass, not the current one.</summary>
        [Fact(DisplayName = "An abandoned message is retried on the next read, with the same id and the next attempt")]
        public async Task AbandonedMessageIsRetriedOnNextRead()
        {
            var outbox = new MemoryOutbox();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("payload"), CancellationToken.None);

            OutboxMessage? first = null;
            var readInFirstPass = 0;
            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                readInFirstPass++;
                first = pending;
                await outbox.AbandonAsync(pending, new InvalidOperationException("delivery failed"), CancellationToken.None);
            }

            var retried = Assert.Single(await ReadAsync(outbox));
            Assert.Equal(1, readInFirstPass);
            Assert.Equal(first!.MessageId, retried.MessageId);
            Assert.Same(first.Message, retried.Message);
            Assert.Equal(2, retried.Attempt);
            Assert.Empty(await ReadAsync(outbox));
        }

        /// <summary>A message that keeps failing is never dropped, whatever its attempt count.</summary>
        [Fact(DisplayName = "A message abandoned 20 times is still pending")]
        public async Task MessageAbandonedManyTimesIsStillPending()
        {
            var outbox = new MemoryOutbox();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("payload"), CancellationToken.None);

            for (var attempt = 1; attempt <= 20; attempt++)
            {
                await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
                {
                    Assert.Equal(attempt, pending.Attempt);
                    await outbox.AbandonAsync(pending, new InvalidOperationException("delivery failed"), CancellationToken.None);
                }
            }

            Assert.Equal(21, Assert.Single(await ReadAsync(outbox)).Attempt);
        }

        /// <summary>The backlog is visible as gauges on the module's meter: pending count, oldest age, highest attempt.</summary>
        [Fact(DisplayName = "The outbox backlog is published as pending, oldest age and highest attempt gauges")]
        public async Task BacklogIsPublishedAsGauges()
        {
            using var telemetry = new TestModuleTelemetry("gauges");
            var outbox = new MemoryOutbox(telemetry);
            await outbox.PublishMessageAsync(new TestIntegrationEvent("a"), CancellationToken.None);
            await outbox.PublishMessageAsync(new TestIntegrationEvent("b"), CancellationToken.None);
            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                await outbox.AbandonAsync(pending, new InvalidOperationException("delivery failed"), CancellationToken.None);
            }

            var measurements = telemetry.Collect();

            Assert.Equal(2, measurements[MemoryQueue<object>.PendingMetric]);
            Assert.Equal(2, measurements[MemoryQueue<object>.MaxAttemptMetric]);
            Assert.True(measurements[MemoryQueue<object>.OldestAgeMetric] >= 0);
        }

        private static async Task<List<OutboxMessage>> ReadAsync(MemoryOutbox outbox)
        {
            var result = new List<OutboxMessage>();
            await foreach (var message in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                result.Add(message);
                await outbox.CompleteAsync(message, CancellationToken.None);
            }

            return result;
        }
    }
}
