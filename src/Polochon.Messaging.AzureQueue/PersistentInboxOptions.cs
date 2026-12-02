using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging.AzureQueue
{
    /// <summary>
    /// Connects an <see cref="AzureQueueInbox"/> to a specific Azure Storage Queue account and pair
    /// of queues (inbox + error).
    /// </summary>
    public class PersistentInboxOptions
    {
        /// <summary>
        /// The queue service endpoint, e.g. <c>https://{account}.queue.core.windows.net</c>, or
        /// <c>UseDevelopmentStorage=true</c> for the local storage emulator.
        /// </summary>
        public required string QueueEndpoint { get; set; }

        /// <summary>The name of this module's inbox queue.</summary>
        public required string InboxQueueName { get; set; }

        /// <summary>
        /// The name of this module's error queue - where an invalid message ends up: one that could
        /// not be read (see <see cref="AzureQueueInbox.ReceiveMessagesAsync"/>), or whose handling
        /// said it is invalid (see <see cref="IErrorQueue"/>).
        /// </summary>
        public string ErrorQueueName { get; set; } = "error-queue";

        /// <summary>
        /// How long a received message stays invisible to other readers. Renewed every half of it
        /// while the message is being handled, so handling may take longer; it only bounds how
        /// long a message waits after the process handling it stopped, or after a failure, before
        /// it is received again. Between 1 second and 7 days. Defaults to 1 minute.
        /// </summary>
        public TimeSpan VisibilityTimeout { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// The dequeue count above which receiving a message logs a warning: it has been received
        /// that many times without being handled, which points to a bug or an unavailable
        /// dependency. The message is never removed for it. Defaults to 5; must be at least 1.
        /// </summary>
        public int DequeueCountWarningThreshold { get; set; } = 5;

        /// <summary>
        /// Replaced by <see cref="DequeueCountWarningThreshold"/>, which it reads and writes. A valid
        /// message is no longer rejected as poison however often it is received.
        /// </summary>
        [Obsolete("A valid message is no longer rejected after a number of receptions: it stays in the inbox and is retried. This now only sets DequeueCountWarningThreshold, the dequeue count above which a warning is logged: set that instead.")]
        public int MaxDequeueCount
        {
            get => DequeueCountWarningThreshold;
            set => DequeueCountWarningThreshold = value;
        }

        /// <summary>Throws if any setting is out of range.</summary>
        /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
        internal void Validate()
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(DequeueCountWarningThreshold, 1, nameof(DequeueCountWarningThreshold));
            ArgumentOutOfRangeException.ThrowIfLessThan(VisibilityTimeout, TimeSpan.FromSeconds(1), nameof(VisibilityTimeout));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(VisibilityTimeout, TimeSpan.FromDays(7), nameof(VisibilityTimeout));
        }
    }
}
