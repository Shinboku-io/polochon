using System.Text.Json;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Settings for a module's <see cref="SqlServerOutbox{TContext}"/>: leases, retry delays, retention
    /// and how often the table is read.
    /// </summary>
    public sealed class SqlServerOutboxOptions
    {
        /// <summary>
        /// How long a reader holds a message it is delivering before another reader may take it
        /// over. Only held while the message is being delivered: it is released as soon as the
        /// delivery succeeds or fails, so this only delays a retry after a process crash. Whole
        /// seconds, at least one. Defaults to 5 minutes.
        /// </summary>
        public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// How long a delivered or dead-lettered (unreadable) message stays in the table before it is deleted.
        /// Pending messages are never deleted, however old. Whole seconds, zero or more. Defaults
        /// to 1 day.
        /// </summary>
        public TimeSpan Retention { get; set; } = TimeSpan.FromDays(1);

        /// <summary>
        /// The shortest time between two deletions of expired messages. Deletion runs during a
        /// read of the outbox, so it needs no background service of its own. Defaults to 5 minutes.
        /// </summary>
        public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// The most expired messages deleted at once. Kept small so the deletion never holds enough
        /// row locks for SQL Server to lock the whole table, which would block readers. A larger
        /// backlog is deleted over the next cleanups. Defaults to 500.
        /// </summary>
        public int CleanupBatchSize { get; set; } = 500;

        /// <summary>
        /// The most messages leased by one query. Limits how many messages a crashed process holds
        /// back until <see cref="LeaseDuration"/> expires. Defaults to 50.
        /// </summary>
        public int ClaimBatchSize { get; set; } = 50;

        /// <summary>
        /// The delivery attempt above which a failed attempt, or leasing the message again, logs an
        /// error instead of a warning: it keeps failing, which points to a bug or an unavailable
        /// destination. A valid message is never dead-lettered for it: it stays pending and is
        /// retried. Defaults to 5; must be at least 1.
        /// </summary>
        public int AttemptWarningThreshold { get; set; } = 5;

        /// <summary>
        /// Replaced by <see cref="AttemptWarningThreshold"/>, which it reads and writes. A valid
        /// message is no longer sent to the error queue after a number of attempts.
        /// </summary>
        [Obsolete("A valid message is no longer dead-lettered after a number of attempts: it stays pending and is retried with a growing delay (RetryDelay, MaxRetryDelay). This now only sets AttemptWarningThreshold, the attempt above which failures are logged as errors: set that instead.")]
        public int MaxAttempts
        {
            get => AttemptWarningThreshold;
            set => AttemptWarningThreshold = value;
        }

        /// <summary>
        /// How long a message whose delivery failed waits before it is leased again. Doubles with
        /// each further failed attempt, up to <see cref="MaxRetryDelay"/>. Whole seconds, zero or
        /// more: zero retries it on the next read. Defaults to 5 seconds.
        /// </summary>
        public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The longest a message whose delivery failed waits before it is leased again. Whole
        /// seconds, at least <see cref="RetryDelay"/>. Defaults to 5 minutes.
        /// </summary>
        public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// How often the table is read when this process has not written to it since the last read.
        /// Messages this process commits are read on the next relay pass whatever this value; it
        /// only bounds how long a message written by another process, or left behind by a failed
        /// delivery or an expired lease, waits. <see cref="TimeSpan.Zero"/> reads the table on every
        /// relay pass. Defaults to 10 seconds.
        /// </summary>
        public TimeSpan IdlePollInterval { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Whether each integration event is checked, before it is saved, to come back unchanged
        /// when read from the table: its type name must resolve to the same type, and serializing
        /// it, reading it back, then serializing it again must give the same JSON. An event that
        /// fails the check makes the commit throw, so nothing is saved - instead of being saved,
        /// then dead-lettered as unreadable or delivered with missing values once relayed. Typical causes: a
        /// property without a public setter or matching constructor parameter, or one declared as
        /// an abstract type or interface. Costs two extra JSON operations per event. Defaults to
        /// <c>true</c>.
        /// </summary>
        public bool VerifyRoundTrip { get; set; } = true;

        /// <summary>
        /// How integration events are serialized into the table, or <c>null</c> for
        /// <see cref="JsonSerializerDefaults.General"/>. Every process reading the table must use
        /// compatible settings.
        /// </summary>
        public JsonSerializerOptions? SerializerOptions { get; set; }

        /// <summary>Throws if any setting is out of range.</summary>
        /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
        internal void Validate()
        {
            ThrowIfNotWholeSeconds(LeaseDuration, TimeSpan.FromSeconds(1), nameof(LeaseDuration));
            ThrowIfNotWholeSeconds(Retention, TimeSpan.Zero, nameof(Retention));
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(CleanupInterval, TimeSpan.Zero, nameof(CleanupInterval));
            ArgumentOutOfRangeException.ThrowIfLessThan(IdlePollInterval, TimeSpan.Zero, nameof(IdlePollInterval));
            ArgumentOutOfRangeException.ThrowIfLessThan(CleanupBatchSize, 1, nameof(CleanupBatchSize));
            ArgumentOutOfRangeException.ThrowIfLessThan(ClaimBatchSize, 1, nameof(ClaimBatchSize));
            ArgumentOutOfRangeException.ThrowIfLessThan(AttemptWarningThreshold, 1, nameof(AttemptWarningThreshold));
            ThrowIfNotWholeSeconds(RetryDelay, TimeSpan.Zero, nameof(RetryDelay));
            ThrowIfNotWholeSeconds(MaxRetryDelay, RetryDelay, nameof(MaxRetryDelay));
        }

        private static void ThrowIfNotWholeSeconds(TimeSpan value, TimeSpan minimum, string name)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, minimum, name);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value.TotalSeconds, int.MaxValue, name);

            if (value.Ticks % TimeSpan.TicksPerSecond != 0)
            {
                throw new ArgumentOutOfRangeException(name, value, $"{name} must be a whole number of seconds.");
            }
        }
    }
}
