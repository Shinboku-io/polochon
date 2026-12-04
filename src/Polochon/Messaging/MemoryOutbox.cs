using System.Runtime.CompilerServices;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Telemetry;

namespace Polochon.Messaging
{
    /// <summary>
    /// In-memory implementation of <see cref="IOutbox"/>. <b>Not durable</b>: messages do not
    /// survive a process restart, and they are published only once the unit of work committed. It
    /// keeps the event itself, so every event is valid for it.
    /// </summary>
    /// <remarks>
    /// A message given back (<see cref="RetryLaterAsync"/>) goes to the end of the queue, readable
    /// again after its delay; it is never dropped, except from the monitor
    /// (<see cref="AbandonAsync"/>, which moves it to the error queue). A read only returns the
    /// messages queued when it started.
    /// </remarks>
    internal sealed class MemoryOutbox : IOutbox, IOutboxMonitor
    {
        private readonly MemoryQueue<IIntegrationEvent> queue;
        private readonly IErrorQueue errorQueue;
        private readonly MemoryMessagingOptions options;

        public MemoryOutbox(IErrorQueue errorQueue, MemoryMessagingOptions options, IModuleTelemetry? telemetry = null, TimeProvider? timeProvider = null)
        {
            ArgumentNullException.ThrowIfNull(errorQueue);
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();

            this.errorQueue = errorQueue;
            this.options = options;
            queue = new("outbox", timeProvider ?? TimeProvider.System, telemetry);
        }

        public QueueMonitorCapabilities Capabilities => QueueMonitorCapabilities.All;

        public ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);

            _ = queue.Enqueue(message);
            return ValueTask.CompletedTask;
        }

        public MessageValidation Validate(IIntegrationEvent message)
        {
            ArgumentNullException.ThrowIfNull(message);

            // The event itself is kept: nothing to serialize, nothing to lose.
            return MessageValidation.Valid;
        }

        public async IAsyncEnumerable<OutboxMessage> ReadPendingMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var upTo = queue.LastSequence;
            long after = 0;
            Pending? current = null;
            try
            {
                while (!cancellationToken.IsCancellationRequested && queue.TryLease(after, upTo, options.LeaseDuration, out var entry, out var leaseId))
                {
                    after = entry.Sequence;
                    current = new Pending(this, entry, leaseId);
                    yield return current;
                    ReleaseIfUnsettled(current);
                    current = null;
                }
            }
            finally
            {
                // Read but never settled (e.g. the reader stopped): readable again at once.
                if (current is not null)
                {
                    ReleaseIfUnsettled(current);
                }
            }

            await Task.CompletedTask;
        }

        public ValueTask CompleteAsync(OutboxMessage message, CancellationToken cancellationToken)
        {
            var pending = Own(message);
            _ = queue.Complete(pending.Entry, pending.LeaseId);
            pending.Settled = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask RetryLaterAsync(OutboxMessage message, TimeSpan delay, IReadOnlyCollection<string> remainingDestinations, CancellationToken cancellationToken)
        {
            var pending = Own(message);
            ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
            ArgumentNullException.ThrowIfNull(remainingDestinations);

            _ = queue.Requeue(pending.Entry, pending.LeaseId, delay, lastError: null, [.. remainingDestinations]);
            pending.Settled = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask<long> CountAsync(CancellationToken cancellationToken) => ValueTask.FromResult((long)queue.Count);

        /// <inheritdoc/>
        public ValueTask<QueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken) => ValueTask.FromResult(queue.Statistics());

        public ValueTask<MessagePage> PeekAsync(string? cursor, int pageSize, CancellationToken cancellationToken)
            => ValueTask.FromResult(MemoryMonitoring.Page(queue, cursor, pageSize));

        public async ValueTask<bool> AbandonAsync(string messageId, string reason, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);

            if (queue.Find(messageId) is not { } entry)
            {
                return false;
            }

            // Written to the error queue first: if that fails, the message stays in the outbox.
            await errorQueue.PublishFailedMessageAsync(entry.Item, MemoryMonitoring.Abandoned("outbox", reason), cancellationToken);
            return queue.Remove(entry);
        }

        private void ReleaseIfUnsettled(Pending pending)
        {
            if (!pending.Settled)
            {
                pending.Settled = true;
                queue.Release(pending.Entry, pending.LeaseId);
            }
        }

        private Pending Own(OutboxMessage message)
        {
            ArgumentNullException.ThrowIfNull(message);

            if (message is not Pending pending || !ReferenceEquals(pending.Owner, this))
            {
                throw new ArgumentException("The message was not read from this outbox.", nameof(message));
            }

            return pending;
        }

        /// <summary>A message read from this outbox, with the lease that settles it.</summary>
        private sealed class Pending : OutboxMessage
        {
            public Pending(MemoryOutbox owner, MemoryQueue<IIntegrationEvent>.Entry entry, Guid leaseId)
                : base(Guid.Parse(entry.Id), entry.Item, entry.Attempt, entry.Destinations)
            {
                Owner = owner;
                Entry = entry;
                LeaseId = leaseId;
            }

            public MemoryOutbox Owner { get; }

            public MemoryQueue<IIntegrationEvent>.Entry Entry { get; }

            public Guid LeaseId { get; }

            public bool Settled { get; set; }
        }
    }
}
