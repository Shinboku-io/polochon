using System.Runtime.CompilerServices;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Telemetry;

namespace Polochon.Messaging
{
    /// <summary>
    /// In-memory implementation of <see cref="IInbox"/>. <b>Not durable</b>: messages do not
    /// survive a process restart. It keeps the event itself, so every event is valid for it.
    /// </summary>
    /// <remarks>
    /// A message whose handling failed (<see cref="InboxMessage.RetryLaterAsync"/>) goes to the end
    /// of the queue, readable again after <see cref="MemoryMessagingOptions.InboxRetryDelay"/>; it
    /// is never dropped, except from the monitor (<see cref="AbandonAsync"/>, which moves it to the
    /// poison queue). The monitor sees every message, readable or waiting. A message dead-lettered
    /// is written to the module's poison queue first, and stays in the inbox if that fails.
    /// </remarks>
    internal sealed class MemoryInbox : IInbox, IInboxMonitor
    {
        private readonly MemoryQueue<IIntegrationEvent> queue;
        private readonly IPoisonQueue errorQueue;
        private readonly MemoryMessagingOptions options;

        public MemoryInbox(IPoisonQueue errorQueue, MemoryMessagingOptions options, IModuleTelemetry? telemetry = null, TimeProvider? timeProvider = null)
        {
            ArgumentNullException.ThrowIfNull(errorQueue);
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();

            this.errorQueue = errorQueue;
            this.options = options;
            queue = new("inbox", timeProvider ?? TimeProvider.System, telemetry);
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

        public async IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // Only what is queued now: a message given back during this read waits for the next one.
            var upTo = queue.LastSequence;
            long after = 0;
            Received? current = null;
            try
            {
                while (!cancellationToken.IsCancellationRequested && queue.TryLease(after, upTo, options.LeaseDuration, out var entry, out var leaseId))
                {
                    after = entry.Sequence;
                    current = new Received(this, entry, leaseId);
                    yield return current;
                    current.ReleaseIfUnsettled();
                    current = null;
                }
            }
            finally
            {
                current?.ReleaseIfUnsettled();
            }

            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<IIntegrationEvent> ReadAllMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var received in ReceiveMessagesAsync(cancellationToken))
            {
                yield return received.Message;

                // The caller is done with it: removed even if it is cancelling now.
                await received.CompleteAsync(CancellationToken.None);
            }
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

            // Written to the poison queue first: if that fails, the message stays in the inbox.
            await errorQueue.PublishFailedMessageAsync(entry.Item, MemoryMonitoring.Abandoned("inbox", reason), cancellationToken);
            return queue.Remove(entry);
        }

        private sealed class Received : InboxMessage
        {
            private readonly MemoryInbox inbox;
            private readonly MemoryQueue<IIntegrationEvent>.Entry entry;
            private readonly Guid leaseId;
            private bool settled;

            public Received(MemoryInbox inbox, MemoryQueue<IIntegrationEvent>.Entry entry, Guid leaseId)
                : base(entry.Id, entry.Item, entry.Attempt)
            {
                this.inbox = inbox;
                this.entry = entry;
                this.leaseId = leaseId;
            }

            public override ValueTask CompleteAsync(CancellationToken cancellationToken)
            {
                Settle();
                _ = inbox.queue.Complete(entry, leaseId);
                return ValueTask.CompletedTask;
            }

            public override async ValueTask DeadLetterAsync(Exception reason, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(reason);
                ThrowIfSettled();

                // Throws if the poison queue fails: left unsettled, the message is released, not removed.
                await inbox.errorQueue.PublishFailedMessageAsync(Message, reason, cancellationToken);
                Settle();
                _ = inbox.queue.Complete(entry, leaseId);
            }

            public override ValueTask RetryLaterAsync(Exception reason, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(reason);
                Settle();

                var error = $"{reason.GetType().FullName}: {reason.Message}";
                _ = inbox.queue.Requeue(entry, leaseId, inbox.options.InboxRetryDelay, error, destinations: null);
                return ValueTask.CompletedTask;
            }

            public void ReleaseIfUnsettled()
            {
                if (!settled)
                {
                    settled = true;
                    inbox.queue.Release(entry, leaseId);
                }
            }

            private void Settle()
            {
                ThrowIfSettled();
                settled = true;
            }

            private void ThrowIfSettled()
            {
                if (settled)
                {
                    throw new InvalidOperationException("This inbox message has already been settled.");
                }
            }
        }
    }
}
