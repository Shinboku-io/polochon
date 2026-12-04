using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// The raw SQL statements <see cref="SqlServerOutbox{TContext}"/> runs against one outbox table.
    /// Raw SQL because claiming relies on table hints EF Core cannot express: <c>UPDLOCK</c> and
    /// <c>READPAST</c> let concurrent readers each lease different rows, skipping (not waiting on)
    /// rows another reader is leasing or a writer has not committed yet. Every date comes from the
    /// database clock, so leases hold across processes whatever their own clocks say.
    /// </summary>
    internal sealed class OutboxSql
    {
        private static readonly ConcurrentDictionary<Type, OutboxSql> Cache = new();

        private OutboxSql(string table)
        {
            Claim = $"""
                WITH [batch] AS (
                    SELECT TOP (@batch) [Sequence], [MessageId], [MessageType], [Payload], [Attempts], [LeaseId], [LockedUntil], [Destinations]
                    FROM {table} WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE [ProcessedAt] IS NULL
                      AND [Sequence] > @after
                      AND ([LockedUntil] IS NULL OR [LockedUntil] < SYSUTCDATETIME())
                    ORDER BY [Sequence]
                )
                UPDATE [batch]
                SET [LeaseId] = @lease,
                    [LockedUntil] = DATEADD(second, @leaseSeconds, SYSUTCDATETIME()),
                    [Attempts] = [Attempts] + 1
                OUTPUT inserted.[Sequence], inserted.[MessageId], inserted.[MessageType], inserted.[Payload], inserted.[Attempts], inserted.[Destinations];
                """;

            Complete = $"""
                UPDATE {table}
                SET [ProcessedAt] = SYSUTCDATETIME(), [LeaseId] = NULL, [LockedUntil] = NULL, [LastError] = @error
                WHERE [Sequence] = @sequence AND [LeaseId] = @lease;
                """;

            Release = $"""
                UPDATE {table}
                SET [LeaseId] = NULL,
                    [LockedUntil] = CASE WHEN @delaySeconds > 0 THEN DATEADD(second, @delaySeconds, SYSUTCDATETIME()) END,
                    [Attempts] = [Attempts] - @undo,
                    [LastError] = COALESCE(@error, [LastError]),
                    [Destinations] = COALESCE(@destinations, [Destinations])
                WHERE [Sequence] = @sequence AND [LeaseId] = @lease;
                """;

            Abandon = $"""
                UPDATE {table}
                SET [ProcessedAt] = SYSUTCDATETIME(), [LeaseId] = NULL, [LockedUntil] = NULL, [LastError] = @error
                WHERE [MessageId] = @messageId AND [ProcessedAt] IS NULL;
                """;

            Statistics = $"""
                SELECT COUNT_BIG(*) AS [Count],
                       MIN([CreatedAt]) AS [OldestCreatedAt],
                       COUNT_BIG(CASE WHEN [LockedUntil] > SYSUTCDATETIME() THEN 1 END) AS [Waiting],
                       MAX([Attempts]) AS [MaxAttempt]
                FROM {table}
                WHERE [ProcessedAt] IS NULL;
                """;

            Cleanup = $"""
                DELETE TOP (@batch) FROM {table} WITH (READPAST, ROWLOCK)
                WHERE [ProcessedAt] < DATEADD(second, -@retentionSeconds, SYSUTCDATETIME());
                """;
        }

        /// <summary>
        /// Leases up to <c>@batch</c> pending rows after <c>@after</c>, in sequence order, that no
        /// one holds a live lease on: sets <c>@lease</c> on them for <c>@leaseSeconds</c>, counts
        /// the attempt, and returns them.
        /// </summary>
        public string Claim { get; }

        /// <summary>Marks a leased row processed, with <c>@error</c> as the reason when it is dead-lettered.</summary>
        public string Complete { get; }

        /// <summary>
        /// Gives a leased row back, readable again in <c>@delaySeconds</c> (at once when 0),
        /// recording <c>@error</c> and <c>@destinations</c> when not null, and taking <c>@undo</c>
        /// (0 or 1) off its attempts when it was never handed out.
        /// </summary>
        public string Release { get; }

        /// <summary>Marks the pending row <c>@messageId</c> processed with <c>@error</c>, whoever leases it.</summary>
        public string Abandon { get; }

        /// <summary>
        /// Counts the pending rows, with the oldest one's creation time, how many are leased or
        /// waiting for a retry, and the highest attempt number: read from the claim index alone.
        /// </summary>
        public string Statistics { get; }

        /// <summary>Deletes up to <c>@batch</c> rows processed more than <c>@retentionSeconds</c> ago.</summary>
        public string Cleanup { get; }

        /// <summary>
        /// The statements for the outbox table mapped in <paramref name="context"/>'s model.
        /// </summary>
        /// <exception cref="InvalidOperationException">The model does not map the outbox table.</exception>
        public static OutboxSql For(DbContext context)
            => Cache.GetOrAdd(context.GetType(), static (_, model) => Create(model), context.Model);

        /// <summary>
        /// Throws if <paramref name="context"/>'s model does not map the outbox table.
        /// </summary>
        /// <exception cref="InvalidOperationException">The model does not map the outbox table.</exception>
        public static void EnsureMapped(DbContext context)
        {
            if (context.Model.FindEntityType(typeof(OutboxRecord)) is null)
            {
                throw NotMapped(context.GetType());
            }
        }

        private static OutboxSql Create(Microsoft.EntityFrameworkCore.Metadata.IModel model)
        {
            var entity = model.FindEntityType(typeof(OutboxRecord));
            var tableName = entity?.GetTableName();
            if (entity is null || tableName is null)
            {
                throw NotMapped(null);
            }

            var schema = entity.GetSchema();
            var table = schema is null ? Quote(tableName) : $"{Quote(schema)}.{Quote(tableName)}";

            return new OutboxSql(table);
        }

        private static string Quote(string identifier) => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";

        private static InvalidOperationException NotMapped(Type? contextType)
            => new($"The outbox table is not mapped in {contextType?.Name ?? "the module's DbContext"}: call modelBuilder.AddPolochonOutbox() in its OnModelCreating, then add a migration.");
    }
}
