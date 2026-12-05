using Microsoft.Extensions.Logging.Abstractions;
using Polochon.Messaging;
using Polochon.Tests.Domain;
using Xunit;

namespace Polochon.Tests.Messaging
{
    /// <summary>
    /// Tests for <see cref="MemoryPoisonQueue"/>: the default, in-memory <c>IPoisonQueue</c> every
    /// module gets out of the box.
    /// </summary>
    public sealed class MemoryPoisonQueueTests
    {
        /// <summary>A published failure is recorded, along with the exception that caused it.</summary>
        [Fact]
        public async Task PublishFailedMessageAsync_RecordsMessageAndException()
        {
            var errorQueue = new MemoryPoisonQueue(NullLogger<MemoryPoisonQueue>.Instance);
            var message = new TestIntegrationEvent("payload");
            var exception = new InvalidOperationException("handler blew up");

            await errorQueue.PublishFailedMessageAsync(message, exception, CancellationToken.None);

            var failure = Assert.Single(errorQueue.Failures);
            Assert.Same(message, failure.Message);
            Assert.Same(exception, failure.Exception);
        }

        /// <summary>Failures accumulate in publish order.</summary>
        [Fact]
        public async Task PublishFailedMessageAsync_MultipleFailures_AreRecordedInOrder()
        {
            var errorQueue = new MemoryPoisonQueue(NullLogger<MemoryPoisonQueue>.Instance);
            var first = new TestIntegrationEvent("first");
            var second = new TestIntegrationEvent("second");

            await errorQueue.PublishFailedMessageAsync(first, new InvalidOperationException("one"), CancellationToken.None);
            await errorQueue.PublishFailedMessageAsync(second, new InvalidOperationException("two"), CancellationToken.None);

            Assert.Equal([first, second], errorQueue.Failures.Select(f => f.Message));
        }

        /// <summary>The monitor pages through the error queue and deletes a message for good.</summary>
        [Fact(DisplayName = "The error queue monitor pages through messages and deletes one")]
        public async Task MonitorPagesAndDeletes()
        {
            var errorQueue = new MemoryPoisonQueue(NullLogger<MemoryPoisonQueue>.Instance);
            await errorQueue.PublishFailedMessageAsync(new TestIntegrationEvent("one"), new InvalidOperationException("bad one"), CancellationToken.None);
            await errorQueue.PublishUnreadableMessageAsync(new Abstractions.Messaging.UnreadableMessage("inbox", "42", "Gone.Type, Gone", "{}", 3), new InvalidOperationException("bad two"), CancellationToken.None);

            var first = await errorQueue.PeekAsync(null, 1, CancellationToken.None);
            var second = await errorQueue.PeekAsync(first.NextCursor, 1, CancellationToken.None);

            Assert.Equal(2, await errorQueue.CountAsync(CancellationToken.None));
            Assert.Contains("one", first.Messages[0].Content, StringComparison.Ordinal);
            Assert.Contains("bad one", first.Messages[0].LastError, StringComparison.Ordinal);
            Assert.Equal("Gone.Type, Gone", second.Messages[0].MessageType);
            Assert.Equal(3, second.Messages[0].Attempt);
            Assert.Null(second.NextCursor);

            Assert.True(await errorQueue.DeleteAsync(first.Messages[0].Id, CancellationToken.None));
            Assert.False(await errorQueue.DeleteAsync(first.Messages[0].Id, CancellationToken.None));
            Assert.Equal(1, await errorQueue.CountAsync(CancellationToken.None));
        }

        /// <summary>Only the last messages are kept in memory, so a stream of failures cannot exhaust it.</summary>
        [Fact(DisplayName = "The in-memory error queue keeps only its last 1000 messages")]
        public async Task KeepsOnlyTheLastMessages()
        {
            var errorQueue = new MemoryPoisonQueue(NullLogger<MemoryPoisonQueue>.Instance);
            for (var i = 0; i < MemoryPoisonQueue.Capacity + 5; i++)
            {
                await errorQueue.PublishFailedMessageAsync(new TestIntegrationEvent($"m{i}"), new InvalidOperationException("x"), CancellationToken.None);
            }

            Assert.Equal(MemoryPoisonQueue.Capacity, await errorQueue.CountAsync(CancellationToken.None));
            Assert.Equal("m5", ((TestIntegrationEvent)errorQueue.Failures.First().Message).Payload);
        }
    }
}
