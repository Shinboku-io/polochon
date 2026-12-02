using System.Runtime.CompilerServices;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging
{
    /// <summary>
    /// Adapts a message read from an inbox that only implements <see cref="IInboxReader"/> - which
    /// removes a message as it returns it - to an <see cref="InboxMessage"/>. Completing it does
    /// nothing, dead-lettering it sends it to the module's error queue, and abandoning it writes it
    /// back into the inbox once the read is over, when the inbox is also an <see cref="IInboxWriter"/>.
    /// Otherwise, as it is no longer anywhere, it goes to the error queue rather than being lost.
    /// </summary>
    internal sealed class ConsumedInboxMessage : InboxMessage
    {
        private readonly List<IIntegrationEvent>? writeBacks;
        private readonly IErrorQueue errorQueue;

        private ConsumedInboxMessage(IIntegrationEvent message, List<IIntegrationEvent>? writeBacks, IErrorQueue errorQueue)
            : base(message, attempt: 1)
        {
            this.writeBacks = writeBacks;
            this.errorQueue = errorQueue;
        }

        /// <summary>
        /// Reads <paramref name="reader"/>, then writes the abandoned messages back into it. Not
        /// during the read: such an inbox may hand a message written back straight out again, and
        /// the read would never end.
        /// </summary>
        public static async IAsyncEnumerable<InboxMessage> ReadAsync(IInboxReader reader, IErrorQueue errorQueue, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var inbox = reader as IInboxWriter;
            var writeBacks = inbox is null ? null : new List<IIntegrationEvent>();
            try
            {
                await foreach (var message in reader.ReadAllMessagesAsync(cancellationToken))
                {
                    yield return new ConsumedInboxMessage(message, writeBacks, errorQueue);
                }
            }
            finally
            {
                if (inbox is not null)
                {
                    foreach (var message in writeBacks!)
                    {
                        await inbox.PublishMessageAsync(message, CancellationToken.None);
                    }
                }
            }
        }

        public override ValueTask CompleteAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public override ValueTask DeadLetterAsync(Exception reason, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(reason);

            return errorQueue.PublishFailedMessageAsync(Message, reason, cancellationToken);
        }

        public override ValueTask AbandonAsync(Exception reason, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(reason);

            if (writeBacks is null)
            {
                return errorQueue.PublishFailedMessageAsync(Message, reason, cancellationToken);
            }

            writeBacks.Add(Message);
            return ValueTask.CompletedTask;
        }
    }
}
