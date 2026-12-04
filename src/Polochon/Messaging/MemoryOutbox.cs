using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
    /// again after its delay; it is never dropped: it only leaves for its own error queue
    /// (<see cref="ErrorQueue"/>), from the monitor (<see cref="AbandonAsync"/>) or from the event
    /// bus (<see cref="DeadLetterAsync"/>), and can be requeued from there. A read only returns the
    /// messages queued when it started.
    /// </remarks>
    internal sealed class MemoryOutbox : IOutbox, IOutboxMonitor
    {
        private readonly MemoryQueue<IIntegrationEvent> queue;
        private readonly MemoryOutboxErrorQueue errorQueue;
        private readonly MemoryMessagingOptions options;

        public MemoryOutbox(MemoryMessagingOptions options, IModuleTelemetry? telemetry = null, TimeProvider? timeProvider = null, ILogger<MemoryOutbox>? logger = null)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();

            this.options = options;
            var time = timeProvider ?? TimeProvider.System;
            queue = new("outbox", time, telemetry);
            errorQueue = new MemoryOutboxErrorQueue((message, destinations) => queue.Enqueue(message, destinations), (ILogger?)logger ?? NullLogger.Instance, time);
        }

        /// <inheritdoc/>
        public IOutboxErrorQueueMonitor ErrorQueue => errorQueue;

        /// <summary>The error queue, with the events it holds.</summary>
        internal MemoryOutboxErrorQueue Errors => errorQueue;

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

        public ValueTask<AbandonOutcome> AbandonAsync(string messageId, string reason, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);

            // A message being relayed stays: some destinations may already have it.
            var outcome = queue.TryTake(messageId, out var entry);
            if (outcome == AbandonOutcome.Abandoned)
            {
                errorQueue.Add(entry!.Item, entry.Destinations, Math.Max(entry.Attempt, 1), MemoryMonitoring.Abandoned("outbox", reason));
            }

            return ValueTask.FromResult(outcome);
        }

        public ValueTask DeadLetterAsync(OutboxMessage message, IReadOnlyCollection<string> remainingDestinations, Exception reason, CancellationToken cancellationToken)
        {
            var pending = Own(message);
            ArgumentNullException.ThrowIfNull(remainingDestinations);
            ArgumentNullException.ThrowIfNull(reason);

            if (queue.Complete(pending.Entry, pending.LeaseId))
            {
                errorQueue.Add(pending.Message, [.. remainingDestinations], pending.Attempt, reason);
            }

            pending.Settled = true;
            return ValueTask.CompletedTask;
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
