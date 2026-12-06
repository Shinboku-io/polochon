namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// How Polochon's SQL Server tables are named, so they follow the database's own conventions:
    /// schema, table, column, index and primary key names.
    /// </summary>
    /// <remarks>
    /// Column names left to EF Core (<see cref="ColumnName"/> <c>null</c>) follow the model's naming
    /// conventions, e.g. <c>EFCore.NamingConventions</c>' snake_case: the queues' raw SQL reads every
    /// name back from the model, whatever it ends up being.
    /// </remarks>
    public abstract class SqlServerTableNaming
    {
        /// <summary>The tables' schema, or <c>null</c> for the model's default schema (<c>HasDefaultSchema</c>).</summary>
        public string? Schema { get; set; }

        /// <summary>
        /// Names a column from its property name (e.g. <c>MessageId</c>); <c>null</c> (the default)
        /// leaves it to EF Core and the model's naming conventions.
        /// </summary>
        public Func<string, string>? ColumnName { get; set; }

        /// <summary>
        /// Names an index from its table name and purpose (e.g. <c>Pending</c>, <c>FailedAt</c>);
        /// <c>null</c> (the default) gives <c>IX_{table}_{purpose}</c>.
        /// </summary>
        public Func<string, string, string>? IndexName { get; set; }

        /// <summary>
        /// Names a table's primary key from its table name; <c>null</c> (the default) leaves it to
        /// EF Core (<c>PK_{table}</c>).
        /// </summary>
        public Func<string, string>? KeyName { get; set; }

        internal string Index(string table, string purpose) => IndexName?.Invoke(table, purpose) ?? $"IX_{table}_{purpose}";

        internal void Validate()
        {
            if (Schema is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(Schema, nameof(Schema));
            }
        }
    }

    /// <summary>
    /// The names of the outbox table and of its error queue table - see
    /// <see cref="ModelBuilderExtensions.AddPolochonOutbox"/>.
    /// </summary>
    public sealed class SqlServerOutboxTables : SqlServerTableNaming
    {
        /// <summary>The outbox table's name. Defaults to <c>OutboxMessages</c>.</summary>
        public string TableName { get; set; } = ModelBuilderExtensions.DefaultTableName;

        /// <summary>The name of the outbox's error queue table. Defaults to <c>OutboxErrors</c>.</summary>
        public string ErrorTableName { get; set; } = ModelBuilderExtensions.DefaultOutboxErrorTableName;
    }

    /// <summary>
    /// The names of the inbox table and of its poison table - see
    /// <see cref="ModelBuilderExtensions.AddPolochonInbox"/> - or of the worker inbox table and of its
    /// poison table - see <see cref="ModelBuilderExtensions.AddPolochonWorkerInbox"/>.
    /// </summary>
    public sealed class SqlServerInboxTables : SqlServerTableNaming
    {
        /// <summary>The inbox table's name. Defaults to <c>InboxMessages</c> (<c>WorkerMessages</c> for a worker inbox).</summary>
        public string TableName { get; set; } = ModelBuilderExtensions.DefaultInboxTableName;

        /// <summary>The name of the inbox's poison table. Defaults to <c>PoisonMessages</c> (<c>WorkerPoisonMessages</c> for a worker inbox).</summary>
        public string PoisonTableName { get; set; } = ModelBuilderExtensions.DefaultPoisonTableName;
    }

    /// <summary>
    /// The name of the poison queue table when it is mapped alone - see
    /// <see cref="ModelBuilderExtensions.AddPolochonPoisonQueue"/>. <see cref="SqlServerInboxTables"/>
    /// names it with its inbox table.
    /// </summary>
    public sealed class SqlServerPoisonQueueTable : SqlServerTableNaming
    {
        /// <summary>The poison queue table's name. Defaults to <c>PoisonMessages</c>.</summary>
        public string TableName { get; set; } = ModelBuilderExtensions.DefaultPoisonTableName;
    }
}
