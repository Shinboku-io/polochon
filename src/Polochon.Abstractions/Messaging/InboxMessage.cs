using Polochon.Abstractions.Domain;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// An integration event received from a module's inbox (see <see cref="IInboxReceiver"/>),
    /// which stays in the inbox until it is settled: <see cref="CompleteAsync"/> once handled,
    /// <see cref="DeadLetterAsync"/> if it is invalid, <see cref="AbandonAsync"/> to retry it later.
    /// </summary>
    /// <remarks>
    /// A message never settled is abandoned when the enumeration that returned it ends. A durable
    /// inbox then makes it readable again later, so a crash while handling it does not lose it.
    /// </remarks>
    public abstract class InboxMessage
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="InboxMessage"/> class.
        /// </summary>
        /// <param name="message">The integration event received.</param>
        /// <param name="attempt">How many times the message has been received, this time included: 1 the first time.</param>
        /// <exception cref="ArgumentNullException"><paramref name="message"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="attempt"/> is less than 1.</exception>
        protected InboxMessage(IIntegrationEvent message, int attempt)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

            Message = message;
            Attempt = attempt;
        }

        /// <summary>The integration event received.</summary>
        public IIntegrationEvent Message { get; }

        /// <summary>How many times the message has been received, this time included: 1 the first time.</summary>
        public int Attempt { get; }

        /// <summary>Removes the message from the inbox, once it has been handled.</summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is removed.</returns>
        public abstract ValueTask CompleteAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Moves the message to the module's error queue, with its original content and
        /// <paramref name="reason"/>, then removes it from the inbox. Only for an invalid message
        /// (see <see cref="PoisonMessageException.IsPoison"/>): a valid message that failed is
        /// abandoned instead.
        /// </summary>
        /// <param name="reason">Why the message is invalid.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is in the error queue and removed from the inbox.</returns>
        /// <exception cref="Exception">The error queue could not be written to: the message stays in the inbox.</exception>
        public abstract ValueTask DeadLetterAsync(Exception reason, CancellationToken cancellationToken);

        /// <summary>
        /// Leaves the message in the inbox, to be received again later, after handling it failed
        /// with <paramref name="reason"/>.
        /// </summary>
        /// <param name="reason">Why handling the message failed.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is given back.</returns>
        public abstract ValueTask AbandonAsync(Exception reason, CancellationToken cancellationToken);
    }
}
