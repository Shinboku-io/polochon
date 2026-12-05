namespace Polochon.Messaging
{
    /// <summary>
    /// How an <see cref="InboxProcessor"/> decides when to read its module's inbox.
    /// </summary>
    public enum InboxProcessingMode
    {
        /// <summary>
        /// Reads the inbox on a fixed clock (<see cref="InboxProcessingOptions.Clock"/>). Required
        /// when messages can reach the inbox from outside this process - e.g. a module split into
        /// its own deployment, fed through a persistent inbox by other processes' event buses.
        /// </summary>
        Polling = 0,

        /// <summary>
        /// Reads the inbox only when this process's own <see cref="EventBus"/> delivers a message
        /// into it, plus once at startup to pick up anything a previous run left behind. For a
        /// module hosted in the same process as every module that publishes to it (a modular
        /// monolith): the inbox - even a persistent one - is never read while nothing is delivered,
        /// so an idle module costs no queue or database reads.
        /// </summary>
        InProcess = 1,
    }

    /// <summary>
    /// Configures an <see cref="InboxProcessor"/> - see <c>WithAutoInboxProcessing(InboxProcessingOptions)</c>.
    /// </summary>
    /// <example>
    /// A module of a modular monolith with an Azure Storage Queue inbox, read only on delivery,
    /// with a safety read after 5 idle minutes:
    /// <code>
    /// services.AddPolochon(p => p
    ///     .Declare&lt;SalesModule&gt;(m => m.WithAzureQueueInbox(inboxOptions))
    ///     .Host&lt;SalesModule&gt;(h => h.WithAutoInboxProcessing(new InboxProcessingOptions
    ///     {
    ///         Mode = InboxProcessingMode.InProcess,
    ///         IdleSweep = TimeSpan.FromMinutes(5),
    ///     })));
    /// </code>
    /// </example>
    public sealed class InboxProcessingOptions
    {
        /// <summary>
        /// When to read the inbox. Defaults to <see cref="InboxProcessingMode.Polling"/>, the
        /// behavior of <c>WithAutoInboxProcessing(TimeSpan?)</c>.
        /// </summary>
        public InboxProcessingMode Mode { get; set; } = InboxProcessingMode.Polling;

        /// <summary>
        /// How often to read the inbox in <see cref="InboxProcessingMode.Polling"/> mode. Ignored in
        /// <see cref="InboxProcessingMode.InProcess"/> mode. Defaults to <see cref="InboxProcessor.DefaultClock"/>.
        /// </summary>
        public TimeSpan Clock { get; set; } = InboxProcessor.DefaultClock;

        /// <summary>
        /// In <see cref="InboxProcessingMode.InProcess"/> mode, also reads the inbox once it has
        /// been idle (no delivery) for this long; <c>null</c> (the default) never reads it without a
        /// delivery. Ignored in <see cref="InboxProcessingMode.Polling"/> mode.
        /// </summary>
        /// <remarks>
        /// A safety net for messages that become readable without a new delivery - e.g. one a
        /// persistent inbox makes visible again after a processing attempt was interrupted - which
        /// otherwise wait for the next delivery or restart. Choose it long: it only bounds how late
        /// such a message is processed.
        /// </remarks>
        public TimeSpan? IdleSweep { get; set; }

        /// <summary>
        /// How long to wait before reading the inbox again after a drain stopped on a message that
        /// failed (see <see cref="InboxDrainResult.Error"/>), in either mode. The message stays in
        /// the inbox and is retried. Must be positive. Defaults to 5 seconds.
        /// </summary>
        public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// How many valid messages in a row may fail before a drain stops. A single failing message
        /// does not hold the others back: the drain leaves it in the inbox and goes on. Several in a
        /// row point to something they all depend on being down, so the drain stops instead of
        /// failing every message in turn, and the next one waits <see cref="RetryDelay"/>. Must be at
        /// least 1. Defaults to <see cref="DefaultMaxConsecutiveFailures"/>.
        /// </summary>
        public int MaxConsecutiveFailures { get; set; } = DefaultMaxConsecutiveFailures;

        /// <summary>The default <see cref="MaxConsecutiveFailures"/>, also used by <c>ModuleBase.ProcessInboxAsync</c>.</summary>
        public const int DefaultMaxConsecutiveFailures = 3;

        /// <summary>
        /// Throws if these options cannot drive an <see cref="InboxProcessor"/>.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="Mode"/> is not a defined value, <see cref="Clock"/> is not positive in <see cref="InboxProcessingMode.Polling"/> mode, <see cref="IdleSweep"/> is set but not positive in <see cref="InboxProcessingMode.InProcess"/> mode, <see cref="RetryDelay"/> is not positive, or <see cref="MaxConsecutiveFailures"/> is less than 1.</exception>
        internal void Validate()
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(RetryDelay, TimeSpan.Zero, nameof(RetryDelay));
            ArgumentOutOfRangeException.ThrowIfLessThan(MaxConsecutiveFailures, 1, nameof(MaxConsecutiveFailures));

            switch (Mode)
            {
                case InboxProcessingMode.Polling:
                    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Clock, TimeSpan.Zero, nameof(Clock));
                    break;
                case InboxProcessingMode.InProcess:
                    if (IdleSweep is { } idleSweep)
                    {
                        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(idleSweep, TimeSpan.Zero, nameof(IdleSweep));
                    }

                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(Mode), Mode, "Unknown inbox processing mode.");
            }
        }
    }
}
