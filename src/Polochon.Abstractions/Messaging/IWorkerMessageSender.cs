namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Sends a worker message (<see cref="IWorkerMessage"/>) to the module's own worker inbox, through its
    /// outbox, at once: for code outside a unit of work, such as an integration event handler mapping an
    /// event to a worker message (<see cref="IntegrationEventToWorkerMessageHandler{TEvent, TMessage}"/>), or a
    /// module with no database. Registered in every module's container.
    /// </summary>
    /// <remarks>
    /// A command that changes data raises its worker messages from its entities instead
    /// (<see cref="IWorkerMessageSource"/>): its unit of work saves them in the same transaction as the
    /// changes, so neither is saved without the other.
    /// </remarks>
    public interface IWorkerMessageSender
    {
        /// <summary>
        /// Whether the module can send <paramref name="message"/>: it declares a worker inbox, a worker message
        /// handler for its type, and its outbox can store it.
        /// </summary>
        /// <param name="message">The worker message to check.</param>
        /// <returns>The outcome; never throws for a message that cannot be sent.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="message"/> is <c>null</c>.</exception>
        MessageValidation Validate(IWorkerMessage message);

        /// <summary>
        /// Writes <paramref name="message"/> to the module's outbox, in a transaction of its own, so the event
        /// bus relays it to the module's worker inbox.
        /// </summary>
        /// <param name="message">The worker message to send.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is in the outbox.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="message"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidWorkerMessageException">The module cannot send <paramref name="message"/> (see <see cref="Validate"/>): nothing is written.</exception>
        ValueTask SendAsync(IWorkerMessage message, CancellationToken cancellationToken);
    }
}
