namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Exposes the worker messages an entity has raised since they were last cleared: the unit of work
    /// collects them when it commits, and saves them through the module's outbox in the same transaction as
    /// the changes, like integration events (see <c>Entity&lt;TIdentifier&gt;.AddWorkerMessage</c>).
    /// </summary>
    public interface IWorkerMessageSource
    {
        /// <summary>The worker messages raised since they were last cleared, in the order they were raised.</summary>
        IReadOnlyCollection<IWorkerMessage> WorkerMessages { get; }

        /// <summary>
        /// Clears the raised worker messages. Infrastructure-only: called by the unit of work once they have
        /// been collected. <c>Entity&lt;TIdentifier&gt;</c> implements it explicitly, so it is not part of an
        /// aggregate's ordinary public surface.
        /// </summary>
        void ClearWorkerMessages();
    }
}
