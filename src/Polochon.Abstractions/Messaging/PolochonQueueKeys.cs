namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// The keys under which a module's container registers queues of the usual contracts that are not its
    /// main ones (<c>GetRequiredKeyedService&lt;IInbox&gt;(PolochonQueueKeys.Worker)</c>).
    /// </summary>
    public static class PolochonQueueKeys
    {
        /// <summary>
        /// The worker inbox pair, declared by <c>m.WithWorker(...)</c>: the worker inbox as a keyed
        /// <see cref="IInbox"/>, <see cref="IInboxWriter"/>, <see cref="IInboxReader"/> and
        /// <see cref="IInboxMonitor"/>, its poison queue as a keyed <see cref="IPoisonQueue"/> and
        /// <see cref="IPoisonQueueMonitor"/>. A worker inbox implementation registers its keyed
        /// <see cref="IInbox"/> and <see cref="IPoisonQueue"/>; Polochon derives the others from them.
        /// </summary>
        public const string Worker = "Polochon.Worker";
    }
}
