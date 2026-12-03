using Polochon.Abstractions.Domain;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// An integration event read from a module's outbox, waiting to be settled: completed once
    /// delivered (<see cref="IOutboxReader.CompleteAsync"/>), or given back for a later attempt
    /// (<see cref="IOutboxReader.RetryLaterAsync"/>). An outbox implementation may derive from it
    /// to carry what it needs to settle the message (e.g. a lease).
    /// </summary>
    public class OutboxMessage
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="OutboxMessage"/> class, for a message not
        /// dispatched yet.
        /// </summary>
        /// <param name="messageId">Identifies the message across delivery attempts.</param>
        /// <param name="message">The integration event to deliver.</param>
        /// <param name="attempt">Which delivery attempt this is, starting at 1.</param>
        /// <exception cref="ArgumentNullException"><paramref name="message"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="attempt"/> is less than 1.</exception>
        public OutboxMessage(Guid messageId, IIntegrationEvent message, int attempt)
            : this(messageId, message, attempt, destinations: null)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="OutboxMessage"/> class.
        /// </summary>
        /// <param name="messageId">Identifies the message across delivery attempts.</param>
        /// <param name="message">The integration event to deliver.</param>
        /// <param name="attempt">Which delivery attempt this is, starting at 1.</param>
        /// <param name="destinations">The names of the modules still to deliver to, or <c>null</c> when the message was never dispatched.</param>
        /// <exception cref="ArgumentNullException"><paramref name="message"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="attempt"/> is less than 1.</exception>
        public OutboxMessage(Guid messageId, IIntegrationEvent message, int attempt, IReadOnlyCollection<string>? destinations)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

            MessageId = messageId;
            Message = message;
            Attempt = attempt;
            Destinations = destinations;
        }

        /// <summary>Identifies the message across delivery attempts.</summary>
        public Guid MessageId { get; }

        /// <summary>The integration event to deliver.</summary>
        public IIntegrationEvent Message { get; }

        /// <summary>Which delivery attempt this is, starting at 1.</summary>
        public int Attempt { get; }

        /// <summary>
        /// The names of the modules still to deliver to, set by <see cref="IOutboxReader.RetryLaterAsync"/>;
        /// <c>null</c> when the message was never dispatched, so it goes to every module handling it.
        /// </summary>
        public IReadOnlyCollection<string>? Destinations { get; }
    }
}
