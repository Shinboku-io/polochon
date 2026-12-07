using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Results;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Handles a worker message (<see cref="IWorkerMessage"/>) read from the module's worker inbox, in a
    /// Worker process (<c>p.Worker&lt;TModule&gt;()</c>): the worker counterpart of an
    /// <see cref="ICommandHandler{TCommand}"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Found by the module's assembly scan, like the other handlers, but registered only where the module runs
    /// as a Worker: a Host never builds it, so it may depend on services registered by the module's
    /// <c>ConfigureWorkerServices</c> alone. A worker message type has exactly one handler in its module, like a
    /// command: a module with several fails when it starts.
    /// </para>
    /// <para>
    /// Each message is handled in a DI scope of its own, as the system identity, through the module's message
    /// pipeline, exactly as a command: the kernel's behaviors (telemetry, <see cref="CommandResult"/>
    /// reporting), the module's pipeline behaviors and validators
    /// (<see cref="IMessageValidator{TRequest, TResponse}"/> of <typeparamref name="TMessage"/> and
    /// <see cref="CommandResult"/>, registered in Worker mode only, like the handler), then this handler.
    /// </para>
    /// <para>
    /// The outcome settles the message:
    /// <list type="bullet">
    ///   <item>a successful result: the message is removed from the worker inbox;</item>
    ///   <item>the message is invalid, so handling it again can never succeed - a validator rejected it
    ///   (<see cref="MessageValidationException"/>), the handler threw a <see cref="PoisonMessageException"/>,
    ///   or returned a validation failure (see <see cref="IntegrationEventHandlingException.IsValidationFailure"/>):
    ///   it is moved to the worker inbox's poison queue;</item>
    ///   <item>any other failed result or exception (reported as <see cref="ResultCode.UnexpectedError"/>): the
    ///   message is valid but could not be handled this time, so it stays in the worker inbox and is retried.</item>
    /// </list>
    /// Delivery is at least once: handle a message idempotently.
    /// </para>
    /// </remarks>
    /// <typeparam name="TMessage">The worker message handled.</typeparam>
    public interface IWorkerMessageHandler<in TMessage>
        where TMessage : IWorkerMessage
    {
        /// <summary>Handles <paramref name="message"/>.</summary>
        /// <param name="message">The worker message read from the worker inbox.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The outcome of the work, which settles the message (see the remarks).</returns>
        ValueTask<CommandResult> HandleAsync(TMessage message, CancellationToken cancellationToken = default);
    }
}
