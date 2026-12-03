using Microsoft.EntityFrameworkCore;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Maps the SQL Server outbox table into a module's own <see cref="DbContext"/>, so it is
    /// created by that module's migrations and written in the same transaction as its data.
    /// </summary>
    public static class ModelBuilderExtensions
    {
        /// <summary>The table name used when <see cref="AddPolochonOutbox"/> is not given one.</summary>
        public const string DefaultTableName = "OutboxMessages";

        /// <summary>The longest error text kept in <see cref="OutboxRecord.LastError"/>; longer ones are truncated.</summary>
        public const int MaxErrorLength = 2000;

        /// <summary>The longest <see cref="OutboxRecord.MessageType"/> accepted.</summary>
        public const int MaxMessageTypeLength = 512;

        /// <summary>The longest remaining-destinations list the outbox stores, as JSON.</summary>
        public const int MaxDestinationsLength = 4000;

        /// <summary>The error queue table name used when none is given.</summary>
        public const string DefaultErrorTableName = "ErrorMessages";

        /// <summary>The longest source name and source message id the error queue stores.</summary>
        public const int MaxSourceLength = 512;

        /// <summary>
        /// Maps <see cref="OutboxRecord"/> to the outbox table, with the two filtered indexes it
        /// relies on: one over pending rows, to claim them, and one over processed rows, to delete
        /// the ones past their retention. Call it from <c>OnModelCreating</c>, then add a migration.
        /// </summary>
        /// <remarks>
        /// Modules sharing a database must not share an outbox table, or each one would relay the
        /// other's events: give each module its own schema (e.g. <c>HasDefaultSchema</c>, which this
        /// table follows when <paramref name="schema"/> is <c>null</c>) or its own
        /// <paramref name="tableName"/>.
        /// </remarks>
        /// <param name="modelBuilder">The module's model builder.</param>
        /// <param name="schema">The table's schema, or <c>null</c> for the model's default schema.</param>
        /// <param name="tableName">The table's name.</param>
        /// <returns>The same model builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="modelBuilder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"><paramref name="tableName"/> is empty or whitespace.</exception>
        public static ModelBuilder AddPolochonOutbox(this ModelBuilder modelBuilder, string? schema = null, string tableName = DefaultTableName)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);
            ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

            _ = modelBuilder.Entity<OutboxRecord>(builder =>
            {
                _ = builder.ToTable(tableName, schema);
                _ = builder.HasKey(x => x.Sequence);

                // Column names are pinned: SqlServerOutbox reads and leases rows with raw SQL
                // (table hints EF Core cannot express), so a naming convention must not rename them.
                _ = builder.Property(x => x.Sequence).HasColumnName(nameof(OutboxRecord.Sequence)).UseIdentityColumn();
                _ = builder.Property(x => x.MessageId).HasColumnName(nameof(OutboxRecord.MessageId));
                _ = builder.Property(x => x.MessageType).HasColumnName(nameof(OutboxRecord.MessageType)).HasMaxLength(MaxMessageTypeLength).IsRequired();
                _ = builder.Property(x => x.Payload).HasColumnName(nameof(OutboxRecord.Payload)).IsRequired();
                _ = builder.Property(x => x.CreatedAt).HasColumnName(nameof(OutboxRecord.CreatedAt)).HasDefaultValueSql("SYSUTCDATETIME()");
                _ = builder.Property(x => x.Attempts).HasColumnName(nameof(OutboxRecord.Attempts));
                _ = builder.Property(x => x.LeaseId).HasColumnName(nameof(OutboxRecord.LeaseId));
                _ = builder.Property(x => x.LockedUntil).HasColumnName(nameof(OutboxRecord.LockedUntil));
                _ = builder.Property(x => x.ProcessedAt).HasColumnName(nameof(OutboxRecord.ProcessedAt));
                _ = builder.Property(x => x.LastError).HasColumnName(nameof(OutboxRecord.LastError)).HasMaxLength(MaxErrorLength);
                _ = builder.Property(x => x.Destinations).HasColumnName(nameof(OutboxRecord.Destinations)).HasMaxLength(MaxDestinationsLength);

                // Claim path: only pending rows, in relay order, with the lease expiry to skip
                // leased ones without reading the base table.
                _ = builder.HasIndex(x => x.Sequence)
                    .HasDatabaseName($"IX_{tableName}_Pending")
                    .HasFilter("[ProcessedAt] IS NULL")
                    .IncludeProperties(x => x.LockedUntil);

                // Cleanup path: only processed rows, by age. Kept apart from the claim index so
                // deleting old rows and claiming new ones never read the same index.
                _ = builder.HasIndex(x => x.ProcessedAt)
                    .HasDatabaseName($"IX_{tableName}_Processed")
                    .HasFilter("[ProcessedAt] IS NOT NULL");
            });

            return modelBuilder;
        }

        /// <summary>
        /// Maps the error queue table (see <see cref="SqlServerErrorQueue{TContext}"/>) into the
        /// module's <c>DbContext</c>: one row per invalid or abandoned message, kept until deleted
        /// from its monitor. Add a migration after calling it.
        /// </summary>
        /// <param name="modelBuilder">The model builder of the module's <c>DbContext</c>.</param>
        /// <param name="schema">The table's schema, or <c>null</c> for the model's default schema.</param>
        /// <param name="tableName">The table's name. Modules sharing a database must not share an error table.</param>
        /// <returns>The same model builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="modelBuilder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"><paramref name="tableName"/> is empty.</exception>
        public static ModelBuilder AddPolochonErrorQueue(this ModelBuilder modelBuilder, string? schema = null, string tableName = DefaultErrorTableName)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);
            ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

            _ = modelBuilder.Entity<ErrorRecord>(builder =>
            {
                _ = builder.ToTable(tableName, schema);
                _ = builder.HasKey(x => x.Sequence);
                _ = builder.Property(x => x.Sequence).HasColumnName(nameof(ErrorRecord.Sequence)).UseIdentityColumn();
                _ = builder.Property(x => x.Id).HasColumnName(nameof(ErrorRecord.Id));
                _ = builder.Property(x => x.MessageType).HasColumnName(nameof(ErrorRecord.MessageType)).HasMaxLength(MaxMessageTypeLength).IsRequired();
                _ = builder.Property(x => x.Content).HasColumnName(nameof(ErrorRecord.Content)).IsRequired();
                _ = builder.Property(x => x.Error).HasColumnName(nameof(ErrorRecord.Error)).IsRequired();
                _ = builder.Property(x => x.Source).HasColumnName(nameof(ErrorRecord.Source)).HasMaxLength(MaxSourceLength);
                _ = builder.Property(x => x.SourceMessageId).HasColumnName(nameof(ErrorRecord.SourceMessageId)).HasMaxLength(MaxSourceLength);
                _ = builder.Property(x => x.Attempt).HasColumnName(nameof(ErrorRecord.Attempt));
                _ = builder.Property(x => x.FailedAt).HasColumnName(nameof(ErrorRecord.FailedAt)).HasDefaultValueSql("SYSUTCDATETIME()");
                _ = builder.HasIndex(x => x.Id).IsUnique().HasDatabaseName($"IX_{tableName}_Id");
            });

            return modelBuilder;
        }
    }
}
