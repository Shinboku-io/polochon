using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Results;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Base for a notification handler that reacts to an integration event by translating it into
    /// a command and dispatching it within this module - the common way of consuming a
    /// cross-module integration event in a .NET CQRS modular monolith, instead of acting on the
    /// event directly inside the handler. Keeping translation (<see cref="Map"/>) separate from
    /// dispatch means every write - whether triggered by a user action or by another module's
    /// event - goes through the same command pipeline (validators, pipeline behaviors): the
    /// module's single front door.
    /// </summary>
    /// <remarks>
    /// Register a derived class the same way as any other <see cref="INotificationHandler{TNotification}"/> -
    /// nothing else needs to change: it is discovered by the same assembly scan (<c>AddDispatcher</c>),
    /// wrapped by the same <c>NotificationHandlerWrapper</c>, and counted by
    /// <c>IModularModule.CanHandleIntegrationEvent</c> for inbox routing, because it implements
    /// <see cref="INotificationHandler{TNotification}"/> like any other handler - this base class
    /// only standardizes what a derived handler does once invoked.
    /// </remarks>
    /// <typeparam name="TEvent">The integration event this handler reacts to.</typeparam>
    /// <typeparam name="TCommand">The command <see cref="Map"/> translates the event into.</typeparam>
    public abstract class IntegrationEventToCommandHandler<TEvent, TCommand> : INotificationHandler<TEvent>
        where TEvent : IIntegrationEvent
        where TCommand : ICommand
    {
        private readonly IPolochonDispatcher dispatcher;

        /// <summary>
        /// Initializes a new instance of the <see cref="IntegrationEventToCommandHandler{TEvent, TCommand}"/> class.
        /// </summary>
        /// <param name="dispatcher">Used to send the mapped command through this module's own dispatcher.</param>
        protected IntegrationEventToCommandHandler(IPolochonDispatcher dispatcher)
        {
            this.dispatcher = dispatcher;
        }

        /// <summary>
        /// Translates the integration event into the command to dispatch. Keep this a pure
        /// mapping - no I/O, no business rules - that belongs in the command's own handler, not
        /// here.
        /// </summary>
        /// <param name="integrationEvent">The event to translate.</param>
        /// <returns>The command to dispatch.</returns>
        protected abstract TCommand Map(TEvent integrationEvent);

        /// <summary>
        /// Called once the mapped command has been handled, with its result. By default a failed
        /// result throws an <see cref="IntegrationEventHandlingException"/>, so the event is
        /// reported as failed instead of being silently dropped: the inbox processor moves it to the
        /// inbox's poison queue when <see cref="IsPoison"/> says the result means the event is
        /// invalid, and otherwise keeps it in the inbox and retries it. Override to react to the
        /// outcome (logging, compensation...): an override that does not throw marks the event as
        /// handled, and one throwing a <see cref="PoisonMessageException"/> moves it to the poison queue.
        /// </summary>
        /// <param name="integrationEvent">The event that was handled.</param>
        /// <param name="command">The command the event was mapped to.</param>
        /// <param name="result">The result of the command.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing the async operation.</returns>
        /// <exception cref="IntegrationEventHandlingException">Thrown by default when <paramref name="result"/> is a failure.</exception>
        protected virtual ValueTask OnCommandHandledAsync(TEvent integrationEvent, TCommand command, CommandResult result, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(result);

            return result.IsSuccess
                ? ValueTask.CompletedTask
                : throw new IntegrationEventHandlingException(integrationEvent, result, IsPoison(result));
        }

        /// <summary>
        /// Whether the failed <paramref name="result"/> of the mapped command means the event itself
        /// is invalid, so retrying it can never succeed: it is then moved to the module's error
        /// queue. Otherwise the event stays in the inbox and is retried, however often it fails. By
        /// default, only a validation failure (see <see cref="IntegrationEventHandlingException.IsValidationFailure"/>).
        /// </summary>
        /// <remarks>
        /// Override to also dead-letter business rejections that retrying cannot change, e.g. every
        /// failure but <see cref="ResultCode.UnexpectedError"/> (which unexpected exceptions, such as
        /// an unavailable database, are reported as):
        /// <code>
        /// protected override bool IsPoison(CommandResult result)
        ///     => result.Result.Code != ResultCode.UnexpectedError.Code;
        /// </code>
        /// Keep retried a rejection that may pass later, e.g. one caused by events arriving out of order.
        /// </remarks>
        /// <param name="result">The failed result of the mapped command.</param>
        /// <returns><c>true</c> to move the event to the error queue, <c>false</c> to retry it.</returns>
        protected virtual bool IsPoison(CommandResult result)
            => IntegrationEventHandlingException.IsValidationFailure(result);

        /// <summary>
        /// Explicit implementation: dispatch is fixed by this base class, so a derived class can
        /// only ever supply <see cref="Map"/> and react to the result in
        /// <see cref="OnCommandHandledAsync"/> - it cannot override how (or whether) the mapped
        /// command gets sent.
        /// </summary>
        async ValueTask INotificationHandler<TEvent>.Handle(TEvent notification, CancellationToken cancellationToken)
        {
            var command = Map(notification);
            var result = await dispatcher.SendCommandAsync(command, cancellationToken).ConfigureAwait(false);
            await OnCommandHandledAsync(notification, command, result, cancellationToken).ConfigureAwait(false);
        }
    }
}
