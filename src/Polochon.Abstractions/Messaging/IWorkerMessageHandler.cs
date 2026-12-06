namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Handles a worker message (<see cref="IWorkerMessage"/>) read from the module's worker inbox, in a
    /// Worker process (<c>p.Worker&lt;TModule&gt;()</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Found by the module's assembly scan, like the other handlers, but registered only where the module runs
    /// as a Worker: a Host never builds it, so it may depend on services registered by the module's
    /// <c>ConfigureWorkerServices</c> alone. Each message is handled in a DI scope of its own, as the system
    /// identity.
    /// </para>
    /// <para>
    /// Throw a <see cref="PoisonMessageException"/> (or let a <c>MessageValidationException</c> through) when
    /// the message is invalid: it is moved to the worker inbox's poison queue. Any other exception means the
    /// message is valid but could not be handled this time: it stays in the worker inbox and is retried.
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
        /// <returns>A task that completes once the message is handled.</returns>
        ValueTask HandleAsync(TMessage message, CancellationToken cancellationToken);
    }
}
