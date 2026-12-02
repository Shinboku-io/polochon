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

        /// <summary>The in-memory outbox does not retry: an abandoned message is dropped.</summary>
        [Fact]
        public async Task AbandonAsync_DropsTheMessage()
        {
            var outbox = new MemoryOutbox();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("payload"), CancellationToken.None);
            var pending = Assert.Single(await ReadAsync(outbox));

            await outbox.AbandonAsync(pending, new InvalidOperationException("delivery failed"), CancellationToken.None);

            Assert.Empty(await ReadAsync(outbox));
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
