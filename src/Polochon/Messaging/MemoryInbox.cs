using System.Runtime.CompilerServices;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Telemetry;

namespace Polochon.Messaging
{
    /// <summary>
    /// In-memory implementation of <see cref="IInbox"/>. <b>Not durable</b>: buffered messages do
    /// not survive a process restart, and a message is lost if the process stops while it is being
    /// handled. See the remarks on <see cref="IOutbox"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ReadAllMessagesAsync"/> removes a message as soon as it returns it.
    /// <see cref="ReceiveMessagesAsync"/> also takes it off the buffer, but abandoning it (or not
    /// settling it) queues it again, at the back, for the next read; dead-lettering it hands it to
    /// the module's <see cref="IErrorQueue"/> - queuing it again if that fails.
    /// </para>
    /// <para>
    /// A valid message is never dropped, however often it fails: only a restart clears it. The
    /// backlog is published as gauges on the module's meter (see <see cref="MemoryQueue{T}"/>), so
    /// a growing queue or a message stuck at a high attempt number can be alerted on.
    /// </para>
    /// </remarks>
    internal sealed class MemoryInbox : IInbox, IInboxReceiver
    {
        private readonly MemoryQueue<IIntegrationEvent> queue;
        private readonly IErrorQueue errorQueue;

        public MemoryInbox(IErrorQueue errorQueue)
            : this(errorQueue, null)
        {
        }

        public MemoryInbox(IErrorQueue errorQueue, IModuleTelemetry? telemetry)
        {
            this.errorQueue = errorQueue;
            queue = new("inbox", telemetry);
        }

        public async IAsyncEnumerable<IIntegrationEvent> ReadAllMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested && queue.TryDequeue(out var entry))
            {
                yield return entry.Item;
            }

            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // Only what is queued now: a message abandoned during this read waits for the next one.
            var remaining = queue.Count;
            var outstanding = new List<Received>();
            try
            {
                while (remaining-- > 0 && !cancellationToken.IsCancellationRequested && queue.TryDequeue(out var entry))
                {
                    var received = new Received(this, entry);
                    outstanding.Add(received);
                    yield return received;
                    _ = outstanding.RemoveAll(x => x.Settled);
                }
            }
            finally
            {
                foreach (var received in outstanding.Where(x => !x.Settled))
                {
                    received.PutBack();
                }
            }

            await Task.CompletedTask;
        }

        public ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);

            queue.Enqueue(message);
            return ValueTask.CompletedTask;
        }

        private sealed class Received : InboxMessage
        {
            private readonly MemoryInbox inbox;
            private readonly MemoryQueue<IIntegrationEvent>.Entry entry;

            public Received(MemoryInbox inbox, MemoryQueue<IIntegrationEvent>.Entry entry)
                : base(entry.Item, entry.Attempt)
            {
                this.inbox = inbox;
                this.entry = entry;
            }

            public bool Settled { get; private set; }

            public override ValueTask CompleteAsync(CancellationToken cancellationToken)
            {
                Settle();
                return ValueTask.CompletedTask;
            }

            public override async ValueTask DeadLetterAsync(Exception reason, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(reason);
                ThrowIfSettled();

                // Throws if the error queue fails: left unsettled, the message is queued again.
                await inbox.errorQueue.PublishFailedMessageAsync(Message, reason, cancellationToken);
                Settle();
            }

            public override ValueTask AbandonAsync(Exception reason, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(reason);

                PutBack();
                return ValueTask.CompletedTask;
            }

            public void PutBack()
            {
                Settle();
                inbox.queue.Requeue(entry);
            }

            private void Settle()
            {
                ThrowIfSettled();
                Settled = true;
            }

            private void ThrowIfSettled()
            {
                if (Settled)
                {
                    throw new InvalidOperationException("This inbox message has already been settled.");
                }
            }
        }
    }
}
