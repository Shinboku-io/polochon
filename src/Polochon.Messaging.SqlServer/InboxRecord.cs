namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// The columns of a SQL Server inbox table: one integration event delivered to a module, waiting to
    /// be handled. Not mapped itself: each inbox table has its own sealed record type deriving from it
    /// (e.g. <see cref="InboxRecord"/>), so one <c>DbContext</c> can map several inbox tables.
    /// </summary>
    /// <remarks>
    /// Only the inbox is meant to write to its table. Every date is UTC and set from the database clock
    /// (<c>SYSUTCDATETIME()</c>), never from the application's, so leases and retry delays stay
    /// consistent across every process sharing the table. A row is deleted once handled, or moved to
    /// the inbox's poison table: every row in the table is still to be handled.
    /// </remarks>
    public abstract class InboxRecordBase
    {
        /// <summary>Insertion order, and primary key: messages are received in this order.</summary>
        public long Sequence { get; set; }

        /// <summary>Identifies the message in its inbox (see <c>InboxMessage.Id</c> and <c>IInboxMonitor</c>).</summary>
        public Guid MessageId { get; set; }

        /// <summary>The event's type, as "Namespace.ClassName, AssemblyName" (no version, no public key).</summary>
        public string MessageType { get; set; } = string.Empty;

        /// <summary>The event, serialized as JSON.</summary>
        public string Payload { get; set; } = string.Empty;

        /// <summary>When the row was inserted (UTC, database clock).</summary>
        public DateTime CreatedAt { get; set; }

        /// <summary>How many times the row was received, including the current reception.</summary>
        public int Attempts { get; set; }

        /// <summary>The lease a reader currently holds on the row, or <c>null</c> if no reader holds one.</summary>
        public Guid? LeaseId { get; set; }

        /// <summary>
        /// Until when readers skip the row (UTC, database clock): the end of the current lease, or of
        /// the retry delay after a failure; <c>null</c> when it is readable now.
        /// </summary>
        public DateTime? LockedUntil { get; set; }

        /// <summary>Why the last attempt failed, if it did.</summary>
        public string? LastError { get; set; }
    }

    /// <summary>
    /// A row of a module's inbox table, mapped by <see cref="ModelBuilderExtensions.AddPolochonInbox"/>
    /// and read by <see cref="SqlServerInbox{TContext}"/>.
    /// </summary>
    public sealed class InboxRecord : InboxRecordBase
    {
    }

    /// <summary>
    /// A row of a module's worker inbox table, mapped by <see cref="ModelBuilderExtensions.AddPolochonWorkerInbox"/>
    /// and read by the worker inbox <c>WithWorker(w => w.WithSqlServerInbox&lt;TContext&gt;())</c> registers:
    /// a worker message the module sent itself, waiting for a Worker.
    /// </summary>
    public sealed class WorkerInboxRecord : InboxRecordBase
    {
    }
}
