using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging
{
    /// <summary>
    /// In-memory, non-durable implementation of <see cref="IOutbox"/>. See the remarks on
    /// <see cref="IOutbox"/>: this is a relay, not a transactional outbox - buffered messages do
    /// not survive a process restart.
    /// </summary>
    /// <remarks>
    /// Reading removes a message at once, so settling it does nothing: an abandoned message is
    /// dropped, not retried (the event bus has already logged why its delivery failed).
    /// </remarks>
    internal sealed class MemoryOutbox : IOutbox
    {
        private readonly Channel<OutboxMessage> channel = Channel.CreateUnbounded<OutboxMessage>();

        public async IAsyncEnumerable<OutboxMessage> ReadPendingMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested && channel.Reader.TryRead(out var message))
            {
                yield return message;
            }

            await Task.CompletedTask;
        }

        public ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);

            return channel.Writer.WriteAsync(new OutboxMessage(Guid.CreateVersion7(), message, attempt: 1), cancellationToken);
        }

        public ValueTask CompleteAsync(OutboxMessage message, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);

            return ValueTask.CompletedTask;
        }

        public ValueTask AbandonAsync(OutboxMessage message, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(exception);

            return ValueTask.CompletedTask;
        }
    }
}
