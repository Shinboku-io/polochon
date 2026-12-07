using Polochon.Abstractions.CQRS;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Thrown while handling a message that is invalid in itself, so handling it again can never
    /// succeed: the message is moved to its queue's dead-letter queue (the poison queue of an inbox or a
    /// worker inbox) instead of being retried.
    /// </summary>
    /// <remarks>
    /// Any other exception means the message is valid but could not be handled this time (a bug or
    /// an unavailable dependency): the message stays where it is and is retried, however often it
    /// fails. See <see cref="IsPoison"/> for every exception treated as poison.
    /// </remarks>
    public sealed class PoisonMessageException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="PoisonMessageException"/> class.
        /// </summary>
        public PoisonMessageException()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="PoisonMessageException"/> class with a
        /// message saying why the message is invalid.
        /// </summary>
        /// <param name="message">Why the message is invalid.</param>
        public PoisonMessageException(string message)
            : base(message)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="PoisonMessageException"/> class with a
        /// message saying why the message is invalid and the exception that showed it.
        /// </summary>
        /// <param name="message">Why the message is invalid.</param>
        /// <param name="innerException">The exception that showed the message is invalid.</param>
        public PoisonMessageException(string message, Exception innerException)
            : base(message, innerException)
        {
        }

        /// <summary>
        /// Whether <paramref name="exception"/>, thrown while handling a message, says the message
        /// itself is invalid (it is moved to the error queue) rather than that handling it failed
        /// this time (it is retried). Poison is:
        /// <list type="bullet">
        ///   <item>a <see cref="PoisonMessageException"/>;</item>
        ///   <item>a <see cref="MessageValidationException"/>;</item>
        ///   <item>an <see cref="IntegrationEventHandlingException"/> flagged as poison (see <see cref="IntegrationEventHandlingException.IsPoison"/>: by default, its command failed validation);</item>
        ///   <item>a <see cref="WorkerMessageHandlingException"/> flagged as poison (see <see cref="WorkerMessageHandlingException.IsPoison"/>: the worker message failed validation);</item>
        ///   <item>an <see cref="AggregateException"/> whose inner exceptions are all poison.</item>
        /// </list>
        /// </summary>
        /// <param name="exception">The exception thrown while handling the message.</param>
        /// <returns><c>true</c> if the message is invalid and must not be retried.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <c>null</c>.</exception>
        public static bool IsPoison(Exception exception)
        {
            ArgumentNullException.ThrowIfNull(exception);

            return exception switch
            {
                PoisonMessageException or MessageValidationException => true,
                IntegrationEventHandlingException handling => handling.IsPoison,
                WorkerMessageHandlingException handling => handling.IsPoison,
                AggregateException aggregate => aggregate.InnerExceptions.Count > 0 && aggregate.InnerExceptions.All(IsPoison),
                _ => false,
            };
        }
    }
}
