namespace Polochon.Messaging
{
    /// <summary>
    /// Outcome of one drain of a module's inbox (see <c>ModuleBase.ProcessInboxAsync</c>): how many
    /// integration events were read, how many failed, and the first failure that left a message in
    /// the inbox.
    /// </summary>
    /// <remarks>
    /// A valid message whose handling fails stays in the inbox to be retried by a later drain, and
    /// the drain goes on with the next one - unless several in a row failed
    /// (<c>InboxProcessingOptions.MaxConsecutiveFailures</c>), which stops it. <see cref="Error"/>
    /// holds the first such failure. Invalid
    /// messages (see <c>PoisonMessageException.IsPoison</c>) are moved to the poison queue and
    /// counted in <see cref="DeadLettered"/>. A failure of the inbox or the poison queue itself stops
    /// the drain.
    /// </remarks>
    /// <param name="Processed">Every message read from the inbox during the drain, successful or not.</param>
    /// <param name="Failed">The messages whose handling threw: those moved to the poison queue, and those left in the inbox to be retried.</param>
    public readonly record struct InboxDrainResult(int Processed, int Failed)
    {
        /// <summary>The messages handled without error.</summary>
        public int Succeeded => Processed - Failed;

        /// <summary>The invalid messages moved to the module's poison queue, then removed from the inbox.</summary>
        public int DeadLettered { get; init; }

        /// <summary>
        /// The first failure that left a message in the inbox, or <c>null</c> if none did: a valid
        /// message whose handling failed, or an inbox or poison queue that could not be read or
        /// written (which also stopped the drain). The message concerned is retried later, so a
        /// caller polling the inbox should back off.
        /// </summary>
        public Exception? Error { get; init; }
    }
}
