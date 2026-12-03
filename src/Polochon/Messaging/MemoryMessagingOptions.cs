namespace Polochon.Messaging
{
    /// <summary>
    /// Settings of a module's in-memory outbox and inbox, the defaults when no persistent provider
    /// is registered. Registered in every module's container with these defaults; replace it there
    /// (e.g. from <c>ConfigureModule</c>) to change them.
    /// </summary>
    public sealed class MemoryMessagingOptions
    {
        /// <summary>
        /// How long an inbox message whose handling failed waits before it is readable again
        /// (<c>InboxMessage.RetryLaterAsync</c>). Must be positive. Defaults to 30 minutes.
        /// </summary>
        public TimeSpan InboxRetryDelay { get; set; } = TimeSpan.FromMinutes(30);

        /// <summary>
        /// How long a message read from the outbox or the inbox stays hidden from other readers
        /// until it is settled. It only matters if its reader stops without settling it. Must be
        /// positive. Defaults to 5 minutes.
        /// </summary>
        public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>Throws if a setting is out of range.</summary>
        /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
        internal void Validate()
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(InboxRetryDelay, TimeSpan.Zero, nameof(InboxRetryDelay));
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseDuration, TimeSpan.Zero, nameof(LeaseDuration));
        }
    }
}
