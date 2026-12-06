using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Maps Polochon's SQL Server queue tables into a module's own <see cref="DbContext"/>, so they
    /// are created by that module's migrations and written in the same transaction as its data.
    /// </summary>
    public static class ModelBuilderExtensions
    {
        /// <summary>The outbox table name used when none is given.</summary>
        public const string DefaultTableName = "OutboxMessages";

        /// <summary>The outbox error queue table name used when none is given.</summary>
        public const string DefaultOutboxErrorTableName = "OutboxErrors";

        /// <summary>The inbox table name used when none is given.</summary>
        public const string DefaultInboxTableName = "InboxMessages";

        /// <summary>The poison queue table name used when none is given.</summary>
        public const string DefaultPoisonTableName = "PoisonMessages";

        /// <summary>The worker inbox table name used when none is given.</summary>
        public const string DefaultWorkerInboxTableName = "WorkerMessages";

        /// <summary>The worker poison queue table name used when none is given.</summary>
        public const string DefaultWorkerPoisonTableName = "WorkerPoisonMessages";

        /// <summary>The longest error text kept in <see cref="OutboxRecord.LastError"/>; longer ones are truncated.</summary>
        public const int MaxErrorLength = 2000;

        /// <summary>The longest <see cref="OutboxRecord.MessageType"/> (and <see cref="InboxRecordBase.MessageType"/>) accepted.</summary>
        public const int MaxMessageTypeLength = 512;

        /// <summary>The longest remaining-destinations list the outbox stores, as JSON.</summary>
        public const int MaxDestinationsLength = 4000;

        /// <summary>The longest source name and source message id the poison queue stores.</summary>
        public const int MaxSourceLength = 512;

        /// <summary>
        /// Maps the outbox table (<see cref="OutboxRecord"/>) and its error queue table
        /// (<see cref="OutboxErrorRecord"/>), with the indexes they rely on. Call it from
        /// <c>OnModelCreating</c>, then add a migration.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The outbox gets three filtered indexes: one over pending rows, to claim them; one over
        /// processed rows, to delete the ones past their retention; one over pending message ids, to
        /// abandon one. Its error queue gets one by id and one by failure time, for purges.
        /// </para>
        /// <para>
        /// Both tables live in the same database, so moving a message between them is a single
        /// transaction. Modules sharing a database must not share these tables, or each one would
        /// relay the other's events: give each module its own schema (e.g. <c>HasDefaultSchema</c>,
        /// which these tables follow unless <see cref="SqlServerTableNaming.Schema"/> is set) or its
        /// own table names.
        /// </para>
        /// </remarks>
        /// <param name="modelBuilder">The module's model builder.</param>
        /// <param name="configure">Names the tables, columns, indexes and keys; <c>null</c> for the defaults.</param>
        /// <returns>The same model builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="modelBuilder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">A table name or the schema is empty, or both tables have the same name.</exception>
        public static ModelBuilder AddPolochonOutbox(this ModelBuilder modelBuilder, Action<SqlServerOutboxTables>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);

            var naming = new SqlServerOutboxTables();
            configure?.Invoke(naming);
            naming.Validate();
            ArgumentException.ThrowIfNullOrWhiteSpace(naming.TableName, nameof(naming.TableName));
            ArgumentException.ThrowIfNullOrWhiteSpace(naming.ErrorTableName, nameof(naming.ErrorTableName));
            if (string.Equals(naming.TableName, naming.ErrorTableName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The outbox and its error queue need two different tables.", nameof(configure));
            }

            var table = naming.TableName;
            _ = modelBuilder.Entity<OutboxRecord>(builder =>
            {
                _ = builder.ToTable(table, naming.Schema);
                Key(builder, x => x.Sequence, table, naming);
                _ = Column(builder.Property(x => x.Sequence), naming).UseIdentityColumn();
                _ = Column(builder.Property(x => x.MessageId), naming);
                _ = Column(builder.Property(x => x.MessageType), naming).HasMaxLength(MaxMessageTypeLength).IsRequired();
                _ = Column(builder.Property(x => x.Payload), naming).IsRequired();
                _ = Column(builder.Property(x => x.CreatedAt), naming).HasDefaultValueSql("SYSUTCDATETIME()");
                _ = Column(builder.Property(x => x.Attempts), naming);
                _ = Column(builder.Property(x => x.LeaseId), naming);
                _ = Column(builder.Property(x => x.LockedUntil), naming);
                var processedAt = Column(builder.Property(x => x.ProcessedAt), naming);
                _ = Column(builder.Property(x => x.LastError), naming).HasMaxLength(MaxErrorLength);
                _ = Column(builder.Property(x => x.Destinations), naming).HasMaxLength(MaxDestinationsLength);

                // Index filters name the column as it ends up, whatever the naming convention.
                var processed = Quote(processedAt.Metadata.GetColumnName());

                // Claim path: only pending rows, in relay order, with the lease expiry to skip
                // leased ones without reading the base table - and what the monitor's statistics
                // read (creation time, attempts), so they never touch the base table either.
                _ = builder.HasIndex(x => x.Sequence)
                    .HasDatabaseName(naming.Index(table, "Pending"))
                    .HasFilter($"{processed} IS NULL")
                    .IncludeProperties(x => new { x.LockedUntil, x.Attempts, x.CreatedAt });

                // Cleanup path: only processed rows, by age. Kept apart from the claim index so
                // deleting old rows and claiming new ones never read the same index.
                _ = builder.HasIndex(x => x.ProcessedAt)
                    .HasDatabaseName(naming.Index(table, "Processed"))
                    .HasFilter($"{processed} IS NOT NULL");

                // Abandon path: a pending row by its message id, as monitors address it. Filtered
                // like the claim index, so it only holds pending rows and stays small.
                _ = builder.HasIndex(x => x.MessageId)
                    .HasDatabaseName(naming.Index(table, "MessageId"))
                    .HasFilter($"{processed} IS NULL")
                    .IsUnique();
            });

            var errorTable = naming.ErrorTableName;
            _ = modelBuilder.Entity<OutboxErrorRecord>(builder =>
            {
                _ = builder.ToTable(errorTable, naming.Schema);
                Key(builder, x => x.Sequence, errorTable, naming);
                _ = Column(builder.Property(x => x.Sequence), naming).UseIdentityColumn();
                _ = Column(builder.Property(x => x.Id), naming);
                _ = Column(builder.Property(x => x.MessageId), naming);
                _ = Column(builder.Property(x => x.MessageType), naming).HasMaxLength(MaxMessageTypeLength).IsRequired();
                _ = Column(builder.Property(x => x.Payload), naming).IsRequired();
                _ = Column(builder.Property(x => x.Destinations), naming).HasMaxLength(MaxDestinationsLength);
                _ = Column(builder.Property(x => x.Error), naming).IsRequired();
                _ = Column(builder.Property(x => x.Attempts), naming);
                _ = Column(builder.Property(x => x.FailedAt), naming).HasDefaultValueSql("SYSUTCDATETIME()");
                _ = builder.HasIndex(x => x.Id).IsUnique().HasDatabaseName(naming.Index(errorTable, "Id"));

                // Purge path: messages that failed before a given time, without scanning the table.
                _ = builder.HasIndex(x => x.FailedAt).HasDatabaseName(naming.Index(errorTable, "FailedAt"));
            });

            return modelBuilder;
        }

        /// <summary>
        /// Maps the inbox table (<see cref="InboxRecord"/>) and its poison table
        /// (<see cref="PoisonRecord"/>), with the indexes they rely on. Call it from
        /// <c>OnModelCreating</c>, then add a migration. <see cref="AddPolochonQueues"/> maps them with
        /// the outbox tables.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A row leaves the inbox table once handled (deleted) or dead-lettered (moved to the poison
        /// table), so every row in it is still to be handled: its claim index, on the insertion order,
        /// needs no filter. It includes the lease expiry, the attempts and the creation time, so
        /// claiming skips leased rows, and the monitor's statistics are computed, without reading the
        /// base table. A unique index by message id serves abandoning a message. The poison table gets
        /// one by id and one by failure time, for purges.
        /// </para>
        /// <para>
        /// Both tables live in the same database, so moving a message between them is a single
        /// statement. Modules sharing a database must not share these tables, or each one would
        /// handle the other's events: give each module its own schema (the default schema, which these
        /// tables follow unless <see cref="SqlServerTableNaming.Schema"/> is set) or its own table names.
        /// The host refuses to start when two modules use the same table.
        /// </para>
        /// <para>
        /// The poison table is the one <see cref="AddPolochonPoisonQueue"/> maps alone, with the same
        /// default name: do not call both.
        /// </para>
        /// </remarks>
        /// <param name="modelBuilder">The module's model builder.</param>
        /// <param name="configure">Names the tables, columns, indexes and keys; <c>null</c> for the defaults.</param>
        /// <returns>The same model builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="modelBuilder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">A table name or the schema is empty, or both tables have the same name.</exception>
        public static ModelBuilder AddPolochonInbox(this ModelBuilder modelBuilder, Action<SqlServerInboxTables>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);

            var naming = new SqlServerInboxTables();
            configure?.Invoke(naming);
            naming.Validate();

            return MapInboxPair<InboxRecord, PoisonRecord>(modelBuilder, naming.TableName, naming.PoisonTableName, naming, nameof(configure));
        }

        /// <summary>
        /// Maps the worker inbox table (<see cref="WorkerInboxRecord"/>) and its poison table
        /// (<see cref="WorkerPoisonRecord"/>), with the indexes they rely on, as <see cref="AddPolochonInbox"/>
        /// maps the inbox pair: for a module declaring a SQL Server worker inbox
        /// (<c>m.WithWorker(w => w.WithSqlServerInbox&lt;TContext&gt;())</c>). Call it from
        /// <c>OnModelCreating</c>, then add a migration.
        /// </summary>
        /// <remarks>
        /// The tables are named <see cref="DefaultWorkerInboxTableName"/> and
        /// <see cref="DefaultWorkerPoisonTableName"/> unless <paramref name="configure"/> renames them (its
        /// <see cref="SqlServerInboxTables.TableName"/> and <see cref="SqlServerInboxTables.PoisonTableName"/>
        /// start with these names). They follow the default schema unless <see cref="SqlServerTableNaming.Schema"/>
        /// is set; modules sharing a database must not share them. The host refuses to start when two queues
        /// use the same table.
        /// </remarks>
        /// <param name="modelBuilder">The module's model builder.</param>
        /// <param name="configure">Names the tables, columns, indexes and keys; <c>null</c> for the defaults.</param>
        /// <returns>The same model builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="modelBuilder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">A table name or the schema is empty, or both tables have the same name.</exception>
        public static ModelBuilder AddPolochonWorkerInbox(this ModelBuilder modelBuilder, Action<SqlServerInboxTables>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);

            var naming = new SqlServerInboxTables { TableName = DefaultWorkerInboxTableName, PoisonTableName = DefaultWorkerPoisonTableName };
            configure?.Invoke(naming);
            naming.Validate();

            return MapInboxPair<WorkerInboxRecord, WorkerPoisonRecord>(modelBuilder, naming.TableName, naming.PoisonTableName, naming, nameof(configure));
        }

        /// <summary>
        /// Maps both queue pairs of a module with their default names: the outbox and its error queue
        /// (<see cref="AddPolochonOutbox"/>), the inbox and its poison queue (<see cref="AddPolochonInbox"/>).
        /// Call it from <c>OnModelCreating</c>, then add a migration.
        /// </summary>
        /// <param name="modelBuilder">The module's model builder.</param>
        /// <returns>The same model builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="modelBuilder"/> is <c>null</c>.</exception>
        public static ModelBuilder AddPolochonQueues(this ModelBuilder modelBuilder)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);

            return modelBuilder.AddPolochonOutbox().AddPolochonInbox();
        }

        /// <summary>
        /// Maps the poison queue table (see <see cref="SqlServerPoisonQueue{TContext}"/>) alone into the
        /// module's <c>DbContext</c>: one row per inbox message the module could not handle, kept
        /// until deleted, requeued or purged from its monitor, with an index by failure time for
        /// purges. Add a migration after calling it.
        /// </summary>
        /// <remarks>
        /// <see cref="AddPolochonInbox"/> maps this table with its inbox table: call that one for a SQL
        /// Server inbox, not both. This one is for a module whose inbox is of another technology, to
        /// drain the rows a SQL Server poison queue wrote up to 0.9.0 (see
        /// <see cref="SqlServerPoisonQueue{TContext}"/>); once they are drained, remove it and add a
        /// migration that drops the table.
        /// </remarks>
        /// <param name="modelBuilder">The model builder of the module's <c>DbContext</c>.</param>
        /// <param name="configure">Names the table, columns, indexes and key; <c>null</c> for the defaults. Modules sharing a database must not share a poison table.</param>
        /// <returns>The same model builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="modelBuilder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">The table name or the schema is empty.</exception>
        public static ModelBuilder AddPolochonPoisonQueue(this ModelBuilder modelBuilder, Action<SqlServerPoisonQueueTable>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);

            var naming = new SqlServerPoisonQueueTable();
            configure?.Invoke(naming);
            naming.Validate();
            ArgumentException.ThrowIfNullOrWhiteSpace(naming.TableName, nameof(naming.TableName));

            MapPoison<PoisonRecord>(modelBuilder, naming.TableName, naming);
            return modelBuilder;
        }

        /// <summary>
        /// Maps an inbox table and its poison table: shared by every inbox pair, each with its own
        /// record types, so one model can map several pairs.
        /// </summary>
        private static ModelBuilder MapInboxPair<TInbox, TPoison>(ModelBuilder modelBuilder, string table, string poisonTable, SqlServerTableNaming naming, string parameterName)
            where TInbox : InboxRecordBase
            where TPoison : PoisonRecordBase
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(table, nameof(SqlServerInboxTables.TableName));
            ArgumentException.ThrowIfNullOrWhiteSpace(poisonTable, nameof(SqlServerInboxTables.PoisonTableName));
            if (string.Equals(table, poisonTable, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The inbox and its poison queue need two different tables.", parameterName);
            }

            _ = modelBuilder.Entity<TInbox>(builder =>
            {
                _ = builder.ToTable(table, naming.Schema);
                Key(builder, x => x.Sequence, table, naming);
                _ = Column(builder.Property(x => x.Sequence), naming).UseIdentityColumn();
                _ = Column(builder.Property(x => x.MessageId), naming);
                _ = Column(builder.Property(x => x.MessageType), naming).HasMaxLength(MaxMessageTypeLength).IsRequired();
                _ = Column(builder.Property(x => x.Payload), naming).IsRequired();
                _ = Column(builder.Property(x => x.CreatedAt), naming).HasDefaultValueSql("SYSUTCDATETIME()");
                _ = Column(builder.Property(x => x.Attempts), naming);
                _ = Column(builder.Property(x => x.LeaseId), naming);
                _ = Column(builder.Property(x => x.LockedUntil), naming);
                _ = Column(builder.Property(x => x.LastError), naming).HasMaxLength(MaxErrorLength);

                // Claim path: rows in receive order, with the lease expiry to skip leased or delayed
                // ones without reading the base table, and what the monitor's statistics read.
                _ = builder.HasIndex(x => x.Sequence)
                    .HasDatabaseName(naming.Index(table, "Pending"))
                    .IncludeProperties(x => new { x.LockedUntil, x.Attempts, x.CreatedAt });

                // Abandon path: a row by its message id, as monitors address it.
                _ = builder.HasIndex(x => x.MessageId)
                    .HasDatabaseName(naming.Index(table, "MessageId"))
                    .IsUnique();
            });

            MapPoison<TPoison>(modelBuilder, poisonTable, naming);
            return modelBuilder;
        }

        private static void MapPoison<TRecord>(ModelBuilder modelBuilder, string table, SqlServerTableNaming naming)
            where TRecord : PoisonRecordBase
            => _ = modelBuilder.Entity<TRecord>(builder =>
            {
                _ = builder.ToTable(table, naming.Schema);
                Key(builder, x => x.Sequence, table, naming);
                _ = Column(builder.Property(x => x.Sequence), naming).UseIdentityColumn();
                _ = Column(builder.Property(x => x.Id), naming);
                _ = Column(builder.Property(x => x.MessageType), naming).HasMaxLength(MaxMessageTypeLength).IsRequired();
                _ = Column(builder.Property(x => x.Content), naming).IsRequired();
                _ = Column(builder.Property(x => x.Error), naming).IsRequired();
                _ = Column(builder.Property(x => x.Source), naming).HasMaxLength(MaxSourceLength);
                _ = Column(builder.Property(x => x.SourceMessageId), naming).HasMaxLength(MaxSourceLength);
                _ = Column(builder.Property(x => x.Attempt), naming);
                _ = Column(builder.Property(x => x.FailedAt), naming).HasDefaultValueSql("SYSUTCDATETIME()");
                _ = builder.HasIndex(x => x.Id).IsUnique().HasDatabaseName(naming.Index(table, "Id"));

                // Purge path: messages that failed before a given time, without scanning the table.
                _ = builder.HasIndex(x => x.FailedAt).HasDatabaseName(naming.Index(table, "FailedAt"));
            });

        private static PropertyBuilder<TProperty> Column<TProperty>(PropertyBuilder<TProperty> property, SqlServerTableNaming naming)
            => naming.ColumnName is { } name ? property.HasColumnName(name(property.Metadata.Name)) : property;

        private static void Key<TEntity>(EntityTypeBuilder<TEntity> builder, Expression<Func<TEntity, object?>> key, string table, SqlServerTableNaming naming)
            where TEntity : class
        {
            var keyBuilder = builder.HasKey(key);
            if (naming.KeyName is { } name)
            {
                _ = keyBuilder.HasName(name(table));
            }
        }

        private static string Quote(string identifier) => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
    }
}
