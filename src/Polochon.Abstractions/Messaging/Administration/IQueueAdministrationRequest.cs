namespace Polochon.Abstractions.Messaging.Administration
{
    /// <summary>
    /// A query or command administering the queues (outbox, inbox, error queue) of one module, for
    /// a dashboard or admin page. Sent through the host's <c>IPolochonDispatcher</c>, it is routed
    /// to the module named by <see cref="Module"/>, and handled there only once that module's
    /// <see cref="IQueueAdministrationPolicy"/> accepted it.
    /// </summary>
    public interface IQueueAdministrationRequest
    {
        /// <summary>The name of the module whose queues to administer.</summary>
        string Module { get; }
    }
}
