using Polochon.Abstractions.Domain;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// An integration event read from a module's outbox, waiting to be settled: completed once
    /// delivered (<see cref="IOutboxReader.CompleteAsync"/>), or abandoned when delivery failed
    /// (<see cref="IOutboxReader.AbandonAsync"/>). An outbox implementation may derive from it to
    /// carry what it needs to settle the message (e.g. a lease).
    /// </summary>
    public class OutboxMessage
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="OutboxMessage"/> class.
        /// </summary>
        /// <param name="messageId">Identifies the message across delivery attempts.</param>
        /// <param name="message">The integration event to deliver.</param>
        /// <param name="attempt">Which delivery attempt this is, starting at 1.</param>
        /// <exception cref="ArgumentNullException"><paramref name="message"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="attempt"/> is less than 1.</exception>
        public OutboxMessage(Guid messageId, IIntegrationEvent message, int attempt)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

            MessageId = messageId;
            Message = message;
            Attempt = attempt;
        }

        /// <summary>
        /// Identifies the message across delivery attempts: the same event read again after a
        /// failed or interrupted delivery keeps the same id, so a receiver can detect duplicates.
        /// </summary>
        public Guid MessageId { get; }

        /// <summary>The integration event to deliver.</summary>
        public IIntegrationEvent Message { get; }

        /// <summary>Which delivery attempt this is, starting at 1.</summary>
        public int Attempt { get; }
    }
}
