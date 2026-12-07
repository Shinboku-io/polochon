namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// The columns of a SQL Server poison table: a message an inbox could not handle - invalid,
    /// unreadable, or abandoned from a monitor - with why and where it came from. Not mapped itself:
    /// each poison table has its own record type deriving from it (e.g. <see cref="PoisonRecord"/>), so
    /// one <c>DbContext</c> can map several poison tables.
    /// </summary>
    public abstract class PoisonRecordBase
    {
        /// <summary>The row's position in the poison queue, assigned by the database.</summary>
        public long Sequence { get; set; }

        /// <summary>Identifies the row (see <c>IPoisonQueueMonitor</c>).</summary>
        public Guid Id { get; set; }

        /// <summary>The message's type name, or <c>"unknown"</c> if it could not be read.</summary>
        public string MessageType { get; set; } = string.Empty;

        /// <summary>The message's content: its JSON, or what was read when it could not be read back.</summary>
        public string Content { get; set; } = string.Empty;

        /// <summary>The exception (message and stack trace) saying why the message is here.</summary>
        public string Error { get; set; } = string.Empty;

        /// <summary>Where the message was read from (e.g. the inbox table), when known.</summary>
        public string? Source { get; set; }

        /// <summary>The message's identifier in <see cref="Source"/>, when known.</summary>
        public string? SourceMessageId { get; set; }

        /// <summary>How many times the message had been read when it came here.</summary>
        public int Attempt { get; set; }

        /// <summary>When the message came here, from the database clock (UTC).</summary>
        public DateTime FailedAt { get; set; }
    }

    /// <summary>
    /// A row of a module's poison table, mapped with its inbox table by
    /// <see cref="ModelBuilderExtensions.AddPolochonInbox"/> (or alone by
    /// <see cref="ModelBuilderExtensions.AddPolochonPoisonQueue"/>), and written by
    /// <see cref="SqlServerInbox{TContext}"/> and <see cref="SqlServerPoisonQueue{TContext}"/>.
    /// </summary>
    public class PoisonRecord : PoisonRecordBase
    {
    }

    /// <summary>
    /// A row of a module's worker poison table, mapped with its worker inbox table by
    /// <see cref="ModelBuilderExtensions.AddPolochonWorkerInbox"/>: a worker message a Worker could not handle.
    /// </summary>
    public sealed class WorkerPoisonRecord : PoisonRecordBase
    {
    }
}
