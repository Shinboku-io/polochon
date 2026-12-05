namespace Polochon.Messaging
{
    /// <summary>
    /// Settings of the <see cref="EventBus"/>: how long an outbox message waits before it is
    /// retried for the modules that did not get it. Registered by <c>AddPolochon()</c> with these
    /// defaults; register your own instance first to change them.
    /// </summary>
    public sealed class EventBusOptions
    {
        /// <summary>
        /// How long a message waits when a module's inbox cannot store it (see
        /// <c>IInboxWriter.Validate</c>), e.g. while that module runs an older version of the
        /// event's type. Must be positive. Defaults to 5 minutes.
        /// </summary>
        public TimeSpan InvalidForInboxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// How long a message waits when writing it to a module's inbox failed (e.g. the queue was
        /// unreachable). Must be positive. Defaults to 30 seconds.
        /// </summary>
        public TimeSpan DeliveryFailureRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How long a message waits when a module it is still to be delivered to is not registered
        /// in this process, or does not handle the event's type here - e.g. a host relaying a
        /// shared durable outbox that does not know every module, or runs an older version of it.
        /// Must be positive. Defaults to 5 minutes.
        /// </summary>
        public TimeSpan UnreachableDestinationRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// After how many delivery attempts a message some modules still did not get is moved to
        /// the outbox's error queue (see <c>IOutboxReader.DeadLetterAsync</c>), with those modules,
        /// instead of being retried again: an operator can requeue it from there, for them only.
        /// <c>null</c> (the default) retries without limit. At least 1 when set.
        /// </summary>
        public int? MaxDeliveryAttempts { get; set; }

        /// <summary>Throws if a setting is out of range.</summary>
        /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
        internal void Validate()
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(InvalidForInboxRetryDelay, TimeSpan.Zero, nameof(InvalidForInboxRetryDelay));
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(DeliveryFailureRetryDelay, TimeSpan.Zero, nameof(DeliveryFailureRetryDelay));
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(UnreachableDestinationRetryDelay, TimeSpan.Zero, nameof(UnreachableDestinationRetryDelay));
            if (MaxDeliveryAttempts is { } maxDeliveryAttempts)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(maxDeliveryAttempts, 1, nameof(MaxDeliveryAttempts));
            }
        }
    }
}
