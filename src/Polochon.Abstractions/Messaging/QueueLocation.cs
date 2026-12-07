using Polochon.Abstractions.Messaging.Administration;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Where one of a module's durable queues lives. A queue implementation registers one in the module's
    /// services for each queue it provides, so the host can check at startup that no two modules share a
    /// queue, and say where each module's queues are.
    /// </summary>
    /// <param name="Queue">Which of the module's queues it is.</param>
    /// <param name="Technology">The queue's technology, e.g. <c>Azure Storage Queue</c> or <c>SQL Server</c>.</param>
    /// <param name="Address">
    /// The queue's address within its technology, identifying it: two modules with the same technology and
    /// address (compared ignoring case) share the queue. Never a secret: it is logged.
    /// </param>
    public sealed record QueueLocation(ModuleQueue Queue, string Technology, string Address)
    {
        /// <summary>Gets the queue's technology and address, e.g. <c>Azure Storage Queue orders.queue.core.windows.net/orders-inbox</c>.</summary>
        /// <returns>The technology, a space, then the address.</returns>
        public override string ToString() => $"{Technology} {Address}";
    }
}
