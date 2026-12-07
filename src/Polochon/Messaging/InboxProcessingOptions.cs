namespace Polochon.Messaging
{
    /// <summary>
    /// Tunes an <see cref="InboxProcessor"/>: a Host's inbox pump (<c>h.WithInboxProcessing(options)</c>), or
    /// a Worker's continuous processing of its worker inbox (<c>w.WithContinuousProcessing(options)</c>).
    /// </summary>
    /// <remarks>
    /// The processor reads the inbox when this process delivers a message to it, and also on
    /// <see cref="Clock"/> when the inbox is durable, since other processes deliver to it too. An in-memory
    /// inbox only receives this process's deliveries: it is read on delivery, and once idle for
    /// <see cref="IdleSweep"/>, for the messages given back for a retry.
    /// </remarks>
    /// <example>
    /// A durable inbox read every 5 seconds, besides this process's deliveries:
    /// <code>
    /// services.AddPolochon(p => p
    ///     .Declare&lt;SalesModule&gt;(m => m.WithAzureQueueInbox(inboxOptions))
    ///     .Host&lt;SalesModule&gt;(h => h.WithInboxProcessing(new InboxProcessingOptions { Clock = TimeSpan.FromSeconds(5) })));
    /// </code>
    /// </example>
    public sealed class InboxProcessingOptions
    {
        /// <summary>The default <see cref="MaxConsecutiveFailures"/>, also used by drains.</summary>
        public const int DefaultMaxConsecutiveFailures = 3;

        /// <summary>
        /// How often a durable inbox is read when no delivery of this process wakes the processor. Ignored for
        /// an in-memory inbox. Must be positive. Defaults to <see cref="InboxProcessor.DefaultClock"/>.
        /// </summary>
        public TimeSpan Clock { get; set; } = InboxProcessor.DefaultClock;

        /// <summary>
        /// How long an in-memory inbox stays unread without a delivery: it is then read anyway, for the
        /// messages given back for a retry, which become readable again without a delivery. Ignored for a
        /// durable inbox, read on <see cref="Clock"/>. Must be positive. Defaults to 1 minute.
        /// </summary>
        public TimeSpan IdleSweep { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// How long to wait before reading the inbox again after a pass stopped on a message that
        /// failed (see <see cref="InboxDrainResult.Error"/>). The message stays in the inbox and is retried.
        /// Must be positive. Defaults to 5 seconds.
        /// </summary>
        public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// How many valid messages in a row may fail before a pass stops. A single failing message
        /// does not hold the others back: the pass leaves it in the inbox and goes on. Several in a
        /// row point to something they all depend on being down, so the pass stops instead of
        /// failing every message in turn, and the next one waits <see cref="RetryDelay"/>. Must be at
        /// least 1. Defaults to <see cref="DefaultMaxConsecutiveFailures"/>.
        /// </summary>
        public int MaxConsecutiveFailures { get; set; } = DefaultMaxConsecutiveFailures;

        /// <summary>
        /// Throws if these options cannot drive an <see cref="InboxProcessor"/>.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="Clock"/>, <see cref="IdleSweep"/> or <see cref="RetryDelay"/> is not positive, or <see cref="MaxConsecutiveFailures"/> is less than 1.</exception>
        internal void Validate()
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Clock, TimeSpan.Zero, nameof(Clock));
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(IdleSweep, TimeSpan.Zero, nameof(IdleSweep));
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(RetryDelay, TimeSpan.Zero, nameof(RetryDelay));
            ArgumentOutOfRangeException.ThrowIfLessThan(MaxConsecutiveFailures, 1, nameof(MaxConsecutiveFailures));
        }
    }
}
