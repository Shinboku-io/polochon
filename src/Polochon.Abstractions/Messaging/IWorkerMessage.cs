namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// A message a module sends itself, through its outbox, to its own worker inbox, where a Worker process
    /// handles it (<see cref="IWorkerMessageHandler{TMessage}"/>): work the module records in a process serving
    /// requests, and does in a process with the rights it needs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Worker messages are internal to their module: keep their types in the module's own assembly, never in
    /// its contracts. Only the module itself writes to its worker inbox, so no other module ever sees them;
    /// modules react to each other through integration events only. To do worker work in reaction to another
    /// module's event, map the event to a worker message (<see cref="IntegrationEventToWorkerMessageHandler{TEvent, TMessage}"/>):
    /// the event goes to the module's inbox, the worker message to its worker inbox.
    /// </para>
    /// <para>
    /// A module sends worker messages in the transaction of a command (<see cref="IWorkerMessageSource"/>,
    /// collected by its unit of work), or at once (<see cref="IWorkerMessageSender"/>). It must declare a
    /// worker inbox and handle the message's type, or sending fails.
    /// </para>
    /// <para>
    /// Like an integration event, a worker message is an immutable record, stored by its type name and JSON,
    /// and handled idempotently: delivery is at least once. It carries what its handler needs, including who
    /// asked for the work when that matters.
    /// </para>
    /// </remarks>
    public interface IWorkerMessage : IQueuedMessage
    {
    }
}
