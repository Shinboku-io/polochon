using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging.AzureQueue
{
    /// <summary>
    /// Connects an <see cref="AzureQueueInbox"/> to a specific Azure Storage Queue account and pair
    /// of queues (inbox + poison queue).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>WithAzureQueueInbox</c> never changes the instance it is given: it reads the names a module
    /// gets from it, so one instance holding only <see cref="QueueEndpoint"/> can serve every module, each
    /// getting queues named after it - and serve a module's worker inbox pair too
    /// (<c>m.WithWorker(w => w.WithAzureQueueInbox(options))</c>), whose unset names default to
    /// <c>{module}-worker</c> and <c>{module}-worker-poison</c>.
    /// </para>
    /// <para>
    /// A name set explicitly wins, for an inbox pair and a worker inbox pair alike: an instance with explicit
    /// names serves one queue pair only. The host refuses to start when two queues share a name.
    /// </para>
    /// </remarks>
    public class PersistentInboxOptions
    {
        /// <summary>
        /// The queue service endpoint, e.g. <c>https://{account}.queue.core.windows.net</c>, or
        /// <c>UseDevelopmentStorage=true</c> for the local storage emulator.
        /// </summary>
        public required string QueueEndpoint { get; set; }

        /// <summary>
        /// The name of this module's inbox queue. When <c>null</c> (the default), <c>WithAzureQueueInbox</c>
        /// names it after the module, in kebab-case: <c>{module}-inbox</c>, e.g. <c>order-history-inbox</c>
        /// for a module named <c>OrderHistory</c> (see <see cref="Abstractions.Modules.ModuleNames.ToKebabCase"/>),
        /// or <c>{module}-worker</c> for a worker inbox. Required when an <see cref="AzureQueueInbox"/> is
        /// created directly.
        /// </summary>
        public string? InboxQueueName { get; set; }

        /// <summary>
        /// The name of this module's poison queue (see <see cref="AzureQueuePoisonQueue"/>), registered
        /// as the module's <see cref="IPoisonQueue"/> by <c>WithAzureQueueInbox</c>: where an invalid
        /// or abandoned message ends up. When <c>null</c> (the default), named after the module:
        /// <c>{module}-poison</c>, e.g. <c>order-history-poison</c>, or <c>{module}-worker-poison</c> for a
        /// worker inbox's poison queue. Required when an
        /// <see cref="AzureQueuePoisonQueue"/> is created directly. Before 0.10 it defaulted to
        /// <c>error-queue</c>: set it to keep that queue.
        /// </summary>
        public string? PoisonQueueName { get; set; }

        /// <summary>
        /// How long a received message stays invisible to other readers. Renewed every half of it
        /// while the message is being handled, so handling may take longer; it only bounds how
        /// long a message waits after the process handling it stopped, or after a failure, before
        /// it is received again. Between 1 second and 7 days. Defaults to 1 minute.
        /// </summary>
        public TimeSpan VisibilityTimeout { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// How long a message whose handling failed stays invisible before it is received again
        /// (<c>InboxMessage.RetryLaterAsync</c>). Between 1 second and 7 days. Defaults to 30 minutes.
        /// </summary>
        public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(30);

        /// <summary>
        /// Whether a failed validation (<see cref="AzureQueueInbox.Validate"/>) carries the event's
        /// full JSON. For debugging only: it may hold personal data. Defaults to <c>false</c>.
        /// </summary>
        public bool IncludePayloadInValidationErrors { get; set; }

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

        /// <summary>
        /// A copy of these options for one module, its queue names filled in: those set here, or those
        /// named after the module. Checks every name against Azure's rules.
        /// </summary>
        /// <param name="moduleName">The module's name.</param>
        /// <returns>A new instance; this one is unchanged.</returns>
        /// <exception cref="ArgumentException">A queue name is not a valid Azure Storage queue name.</exception>
        internal PersistentInboxOptions For(string moduleName) => For(moduleName, "inbox", "poison");

        /// <summary>
        /// A copy of these options for one module's worker inbox pair, its queue names filled in: those set
        /// here, or <c>{module}-worker</c> and <c>{module}-worker-poison</c>. Checks every name against Azure's rules.
        /// </summary>
        /// <param name="moduleName">The module's name.</param>
        /// <returns>A new instance; this one is unchanged.</returns>
        /// <exception cref="ArgumentException">A queue name is not a valid Azure Storage queue name.</exception>
        internal PersistentInboxOptions ForWorker(string moduleName) => For(moduleName, "worker", "worker-poison");

        private PersistentInboxOptions For(string moduleName, string inboxSuffix, string poisonSuffix)
        {
            var copy = (PersistentInboxOptions)MemberwiseClone();
            var module = Abstractions.Modules.ModuleNames.ToKebabCase(moduleName);
            copy.InboxQueueName = InboxQueueName ?? $"{module}-{inboxSuffix}";
            copy.PoisonQueueName = PoisonQueueName ?? $"{module}-{poisonSuffix}";
            AzureQueueNames.ThrowIfInvalid(copy.InboxQueueName, moduleName, nameof(InboxQueueName));
            AzureQueueNames.ThrowIfInvalid(copy.PoisonQueueName, moduleName, nameof(PoisonQueueName));
            return copy;
        }

        /// <summary>Throws if any setting is out of range.</summary>
        /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
        internal void Validate()
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(DequeueCountWarningThreshold, 1, nameof(DequeueCountWarningThreshold));
            ArgumentOutOfRangeException.ThrowIfLessThan(VisibilityTimeout, TimeSpan.FromSeconds(1), nameof(VisibilityTimeout));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(VisibilityTimeout, TimeSpan.FromDays(7), nameof(VisibilityTimeout));
            ArgumentOutOfRangeException.ThrowIfLessThan(RetryDelay, TimeSpan.FromSeconds(1), nameof(RetryDelay));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(RetryDelay, TimeSpan.FromDays(7), nameof(RetryDelay));
        }
    }
}
