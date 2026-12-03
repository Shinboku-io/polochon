namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// One integration event in a module's SQL Server outbox: a row of the table that
    /// <see cref="ModelBuilderExtensions.AddPolochonOutbox"/> maps into the module's own
    /// <c>DbContext</c>. Written in the same transaction as the data whose change raised the event,
    /// then leased, relayed and marked processed by <see cref="SqlServerOutbox{TContext}"/>.
    /// </summary>
    /// <remarks>
    /// Public so a module can query its own outbox (e.g. for an operations page), but only
    /// <see cref="SqlServerOutbox{TContext}"/> is meant to write to it. Every date is UTC and set
    /// from the database clock (<c>SYSUTCDATETIME()</c>), never from the application's, so leases
    /// and retention stay consistent across every process sharing the table.
    /// </remarks>
    public class OutboxRecord
    {
        /// <summary>Insertion order, and primary key: messages are relayed in this order.</summary>
        public long Sequence { get; set; }

        /// <summary>Identifies the message across retries, so a receiver can detect duplicates.</summary>
        public Guid MessageId { get; set; }

        /// <summary>The event's type, as "Namespace.ClassName, AssemblyName" (no version, no public key).</summary>
        public string MessageType { get; set; } = string.Empty;

        /// <summary>The event, serialized as JSON.</summary>
        public string Payload { get; set; } = string.Empty;

        /// <summary>When the row was inserted (UTC, database clock).</summary>
        public DateTime CreatedAt { get; set; }

        /// <summary>How many times the row was leased for delivery, including the current lease.</summary>
        public int Attempts { get; set; }

        /// <summary>The lease currently held on the row, or <c>null</c> if no reader holds one.</summary>
        public Guid? LeaseId { get; set; }

        /// <summary>When the current lease expires (UTC, database clock), or <c>null</c> if the row is not leased.</summary>
        public DateTime? LockedUntil { get; set; }

        /// <summary>
        /// When the row was delivered or dead-lettered (UTC, database clock), or <c>null</c> while
        /// it is still pending. Only processed rows are ever deleted, once older than
        /// <see cref="SqlServerOutboxOptions.Retention"/>.
        /// </summary>
        public DateTime? ProcessedAt { get; set; }

        /// <summary>Why the last delivery attempt failed, or why the row was dead-lettered or abandoned.</summary>
        public string? LastError { get; set; }

        /// <summary>
        /// The names of the modules still to deliver to, as a JSON array, once the message was
        /// retried for some of them only; <c>null</c> until then (every module handling it).
        /// </summary>
        public string? Destinations { get; set; }
    }
}
