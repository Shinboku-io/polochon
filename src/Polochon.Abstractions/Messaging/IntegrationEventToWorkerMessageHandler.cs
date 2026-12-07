using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Base for a notification handler that reacts to an integration event by translating it into a worker
    /// message (<see cref="IWorkerMessage"/>) the module sends itself: the event is handled from the module's
    /// inbox, where it serves requests, and the work it leads to is done by a Worker process, from the
    /// module's worker inbox. The mirror of <see cref="IntegrationEventToCommandHandler{TEvent, TCommand}"/>
    /// for work that needs the Worker's rights.
    /// </summary>
    /// <remarks>
    /// Register it like any other <see cref="INotificationHandler{TNotification}"/>: it is discovered by the
    /// module's assembly scan. The worker message is written to the module's outbox at once
    /// (<see cref="IWorkerMessageSender.SendAsync"/>), and the event bus relays it to the module's worker
    /// inbox, where a Worker runs it through the module's message pipeline (its validators and pipeline
    /// behaviors, then its one <see cref="IWorkerMessageHandler{TMessage}"/>), as a command would be. The module must declare a worker inbox and handle <typeparamref name="TMessage"/>: otherwise
    /// sending throws an <see cref="InvalidWorkerMessageException"/>, and the event stays in the inbox to be
    /// retried. Delivery being at least once, an event handled twice sends its worker message twice: handle
    /// worker messages idempotently.
    /// </remarks>
    /// <typeparam name="TEvent">The integration event this handler reacts to.</typeparam>
    /// <typeparam name="TMessage">The worker message <see cref="Map"/> translates the event into.</typeparam>
    public abstract class IntegrationEventToWorkerMessageHandler<TEvent, TMessage> : INotificationHandler<TEvent>
        where TEvent : IIntegrationEvent
        where TMessage : IWorkerMessage
    {
        private readonly IWorkerMessageSender sender;

        /// <summary>
        /// Initializes a new instance of the <see cref="IntegrationEventToWorkerMessageHandler{TEvent, TMessage}"/> class.
        /// </summary>
        /// <param name="sender">Sends the mapped worker message to this module's worker inbox.</param>
        protected IntegrationEventToWorkerMessageHandler(IWorkerMessageSender sender)
        {
            this.sender = sender;
        }

        /// <summary>
        /// Translates the integration event into the worker message to send. Keep this a pure mapping - no
        /// I/O, no business rules: they belong in the worker message's validators and handler.
        /// </summary>
        /// <param name="integrationEvent">The event to translate.</param>
        /// <returns>The worker message to send.</returns>
        protected abstract TMessage Map(TEvent integrationEvent);

        /// <summary>
        /// Explicit implementation: sending is fixed by this base class, so a derived class only supplies
        /// <see cref="Map"/>.
        /// </summary>
        async ValueTask INotificationHandler<TEvent>.Handle(TEvent notification, CancellationToken cancellationToken)
        {
            var message = Map(notification);
            await sender.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }
    }
}
