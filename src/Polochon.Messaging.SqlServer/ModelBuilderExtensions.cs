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

        /// <summary>The poison queue table name used when none is given.</summary>
        public const string DefaultPoisonTableName = "PoisonMessages";

        /// <summary>The longest error text kept in <see cref="OutboxRecord.LastError"/>; longer ones are truncated.</summary>
        public const int MaxErrorLength = 2000;

        /// <summary>The longest <see cref="OutboxRecord.MessageType"/> accepted.</summary>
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
        /// Maps the poison queue table (see <see cref="SqlServerPoisonQueue{TContext}"/>) into the
        /// module's <c>DbContext</c>: one row per inbox message the module could not handle, kept
        /// until deleted, requeued or purged from its monitor, with an index by failure time for
        /// purges. Add a migration after calling it.
        /// </summary>
        /// <remarks>
        /// Since 0.9.1 nothing registers a SQL Server poison queue on its own: keep the mapping until
        /// the rows an earlier version wrote are drained (see <see cref="SqlServerPoisonQueue{TContext}"/>),
        /// then remove it and add a migration that drops the table.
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

            var table = naming.TableName;
            _ = modelBuilder.Entity<PoisonRecord>(builder =>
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

            return modelBuilder;
        }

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
