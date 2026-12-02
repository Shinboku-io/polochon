using System.Runtime.CompilerServices;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Telemetry;

namespace Polochon.Messaging
{
    /// <summary>
    /// In-memory, non-durable implementation of <see cref="IOutbox"/>. See the remarks on
    /// <see cref="IOutbox"/>: this is a relay, not a transactional outbox - buffered messages do
    /// not survive a process restart.
    /// </summary>
    /// <remarks>
    /// An abandoned message is queued again with its attempt number incremented, so the next relay
    /// pass retries it; it is never dropped. A read only returns the messages queued when it
    /// started, so a message abandoned during a pass is not retried within that same pass. The
    /// backlog is published as gauges on the module's meter (see <see cref="MemoryQueue{T}"/>).
    /// </remarks>
    internal sealed class MemoryOutbox : IOutbox
    {
        private readonly MemoryQueue<(Guid MessageId, IIntegrationEvent Message)> queue;

        public MemoryOutbox()
            : this(null)
        {
        }

        public MemoryOutbox(IModuleTelemetry? telemetry)
        {
            queue = new("outbox", telemetry);
        }

        public async IAsyncEnumerable<OutboxMessage> ReadPendingMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var remaining = queue.Count;
            while (remaining-- > 0 && !cancellationToken.IsCancellationRequested && queue.TryDequeue(out var entry))
            {
                yield return new Pending(entry);
            }

            await Task.CompletedTask;
        }

        public ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);

            queue.Enqueue((Guid.CreateVersion7(), message));
            return ValueTask.CompletedTask;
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

            queue.Requeue(message is Pending pending
                ? pending.Entry
                : new((message.MessageId, message.Message), message.Attempt, System.Diagnostics.Stopwatch.GetTimestamp()));

            return ValueTask.CompletedTask;
        }

        /// <summary>A message read from this outbox, remembering its queue entry for a retry.</summary>
        private sealed class Pending : OutboxMessage
        {
            public Pending(MemoryQueue<(Guid MessageId, IIntegrationEvent Message)>.Entry entry)
                : base(entry.Item.MessageId, entry.Item.Message, entry.Attempt)
            {
                Entry = entry;
            }

            public MemoryQueue<(Guid MessageId, IIntegrationEvent Message)>.Entry Entry { get; }
        }
    }
}
