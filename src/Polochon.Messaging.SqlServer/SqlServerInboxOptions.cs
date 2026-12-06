using System.Text.Json;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Settings for a module's <see cref="SqlServerInbox{TContext}"/>: leases, retry delays and how
    /// many messages are leased at once. Its poison queue (<see cref="SqlServerPoisonQueue{TContext}"/>)
    /// uses the same <see cref="SerializerOptions"/>.
    /// </summary>
    public sealed class SqlServerInboxOptions
    {
        /// <summary>
        /// How long readers skip a message once received, before another reader may receive it. Renewed
        /// every half of it while the message is being handled, so handling may take longer: it only
        /// bounds how long a message waits after the process handling it stopped. Whole seconds, at
        /// least one. Defaults to 1 minute.
        /// </summary>
        public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// How long a message whose handling failed waits before it is received again
        /// (<c>InboxMessage.RetryLaterAsync</c>). Whole seconds, at least one. Defaults to 30 minutes.
        /// </summary>
        public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(30);

        /// <summary>
        /// How long a row whose type this process cannot load waits before it is received again - e.g.
        /// one delivered by a newer version of another module during a rolling deployment. It stays in
        /// the inbox, never dead-lettered. Whole seconds, at least one. Defaults to 5 minutes.
        /// </summary>
        public TimeSpan UnknownTypeRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// The most messages leased by one query. They are handed out one at a time, their lease renewed
        /// together; a larger batch makes fewer queries, but holds more messages back from other readers
        /// meanwhile. Defaults to 10.
        /// </summary>
        public int ClaimBatchSize { get; set; } = 10;

        /// <summary>
        /// The attempt number above which receiving a message logs a warning: it has been received that
        /// many times without being handled, which points to a bug or an unavailable dependency. The
        /// message is never removed for it. Defaults to 5; must be at least 1.
        /// </summary>
        public int AttemptWarningThreshold { get; set; } = 5;

        /// <summary>
        /// Whether a failed validation (see <see cref="SqlServerInbox{TContext}.Validate"/>) carries the
        /// event's full JSON. For debugging only: it may hold personal data. Otherwise only the JSON
        /// paths that change are reported. Defaults to <c>false</c>.
        /// </summary>
        public bool IncludePayloadInValidationErrors { get; set; }

        /// <summary>
        /// How integration events are serialized into the inbox and poison tables, or <c>null</c> for
        /// <see cref="JsonSerializerDefaults.General"/>. Every process writing to or reading the tables
        /// must use compatible settings.
        /// </summary>
        public JsonSerializerOptions? SerializerOptions { get; set; }

        /// <summary>Throws if any setting is out of range.</summary>
        /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
        internal void Validate()
        {
            SqlServerOutboxOptions.ThrowIfNotWholeSeconds(LeaseDuration, TimeSpan.FromSeconds(1), nameof(LeaseDuration));
            SqlServerOutboxOptions.ThrowIfNotWholeSeconds(RetryDelay, TimeSpan.FromSeconds(1), nameof(RetryDelay));
            SqlServerOutboxOptions.ThrowIfNotWholeSeconds(UnknownTypeRetryDelay, TimeSpan.FromSeconds(1), nameof(UnknownTypeRetryDelay));
            ArgumentOutOfRangeException.ThrowIfLessThan(ClaimBatchSize, 1, nameof(ClaimBatchSize));
            ArgumentOutOfRangeException.ThrowIfLessThan(AttemptWarningThreshold, 1, nameof(AttemptWarningThreshold));
        }
    }
}
