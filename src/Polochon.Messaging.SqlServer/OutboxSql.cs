using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// The raw SQL statements <see cref="SqlServerOutbox{TContext}"/> runs against one outbox table.
    /// Raw SQL because claiming relies on table hints EF Core cannot express: <c>UPDLOCK</c> and
    /// <c>READPAST</c> let concurrent readers each lease different rows, skipping (not waiting on)
    /// rows another reader is leasing or a writer has not committed yet. Every date comes from the
    /// database clock, so leases hold across processes whatever their own clocks say.
    /// </summary>
    /// <remarks>
    /// Table and column names are read from the model, as they end up after the mapping's naming
    /// options and the model's naming conventions; result columns are aliased back to the property
    /// names, so the rows read keep their shape.
    /// </remarks>
    internal sealed class OutboxSql
    {
        private static readonly ConditionalWeakTable<IModel, OutboxSql> Cache = new();

        private OutboxSql(string table, Func<string, string> c)
        {
            var sequence = c(nameof(OutboxRecord.Sequence));
            var messageId = c(nameof(OutboxRecord.MessageId));
            var messageType = c(nameof(OutboxRecord.MessageType));
            var payload = c(nameof(OutboxRecord.Payload));
            var createdAt = c(nameof(OutboxRecord.CreatedAt));
            var attempts = c(nameof(OutboxRecord.Attempts));
            var leaseId = c(nameof(OutboxRecord.LeaseId));
            var lockedUntil = c(nameof(OutboxRecord.LockedUntil));
            var processedAt = c(nameof(OutboxRecord.ProcessedAt));
            var lastError = c(nameof(OutboxRecord.LastError));
            var destinations = c(nameof(OutboxRecord.Destinations));

            // What a statement settling a row for the error queue returns: the row as stored.
            var settled = $"inserted.{messageId} AS [MessageId], inserted.{messageType} AS [MessageType], inserted.{payload} AS [Payload], inserted.{attempts} AS [Attempts], inserted.{destinations} AS [Destinations]";

            Claim = $"""
                WITH [batch] AS (
                    SELECT TOP (@batch) {sequence}, {messageId}, {messageType}, {payload}, {attempts}, {leaseId}, {lockedUntil}, {destinations}
                    FROM {table} WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE {processedAt} IS NULL
                      AND {sequence} > @after
                      AND ({lockedUntil} IS NULL OR {lockedUntil} < SYSUTCDATETIME())
                    ORDER BY {sequence}
                )
                UPDATE [batch]
                SET {leaseId} = @lease,
                    {lockedUntil} = DATEADD(second, @leaseSeconds, SYSUTCDATETIME()),
                    {attempts} = {attempts} + 1
                OUTPUT inserted.{sequence} AS [Sequence], inserted.{messageId} AS [MessageId], inserted.{messageType} AS [MessageType], inserted.{payload} AS [Payload], inserted.{attempts} AS [Attempts], inserted.{destinations} AS [Destinations];
                """;

            Complete = $"""
                UPDATE {table}
                SET {processedAt} = SYSUTCDATETIME(), {leaseId} = NULL, {lockedUntil} = NULL, {lastError} = @error
                WHERE {sequence} = @sequence AND {leaseId} = @lease;
                """;

            Release = $"""
                UPDATE {table}
                SET {leaseId} = NULL,
                    {lockedUntil} = CASE WHEN @delaySeconds > 0 THEN DATEADD(second, @delaySeconds, SYSUTCDATETIME()) END,
                    {attempts} = {attempts} - @undo,
                    {lastError} = COALESCE(@error, {lastError}),
                    {destinations} = COALESCE(@destinations, {destinations})
                WHERE {sequence} = @sequence AND {leaseId} = @lease;
                """;

            DeadLetter = $"""
                UPDATE {table}
                SET {processedAt} = SYSUTCDATETIME(), {leaseId} = NULL, {lockedUntil} = NULL, {lastError} = @error
                OUTPUT {settled}
                WHERE {sequence} = @sequence AND {leaseId} = @lease;
                """;

            Abandon = $"""
                UPDATE {table}
                SET {processedAt} = SYSUTCDATETIME(), {leaseId} = NULL, {lockedUntil} = NULL, {lastError} = @error
                OUTPUT {settled}
                WHERE {messageId} = @messageId
                  AND {processedAt} IS NULL
                  AND ({leaseId} IS NULL OR {lockedUntil} IS NULL OR {lockedUntil} < SYSUTCDATETIME());
                """;

            Statistics = $"""
                SELECT COUNT_BIG(*) AS [Count],
                       MIN({createdAt}) AS [OldestCreatedAt],
                       COUNT_BIG(CASE WHEN {lockedUntil} > SYSUTCDATETIME() THEN 1 END) AS [Waiting],
                       MAX({attempts}) AS [MaxAttempt]
                FROM {table}
                WHERE {processedAt} IS NULL;
                """;

            Cleanup = $"""
                DELETE TOP (@batch) FROM {table} WITH (READPAST, ROWLOCK)
                WHERE {processedAt} < DATEADD(second, -@retentionSeconds, SYSUTCDATETIME());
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

        /// <summary>Marks a leased row processed with <c>@error</c>, and returns it as stored, for the error queue.</summary>
        public string DeadLetter { get; }

        /// <summary>
        /// Marks the pending row <c>@messageId</c> processed with <c>@error</c>, unless a reader holds
        /// a live lease on it, and returns it as stored, for the error queue.
        /// </summary>
        public string Abandon { get; }

        /// <summary>
        /// The pending rows' key figures: their count, the oldest creation date, how many wait for a
        /// retry or a lease to expire, and the highest attempt number.
        /// </summary>
        public string Statistics { get; }

        /// <summary>Deletes up to <c>@batch</c> rows processed more than <c>@retentionSeconds</c> ago.</summary>
        public string Cleanup { get; }

        /// <summary>
        /// The statements for the outbox table mapped in <paramref name="context"/>'s model. Built once
        /// per model, not per context type: two modules sharing a context type get a model each (e.g.
        /// each its own default schema), so a table each.
        /// </summary>
        /// <exception cref="InvalidOperationException">The model does not map the outbox table.</exception>
        public static OutboxSql For(DbContext context)
            => Cache.GetValue(context.Model, static model => Create(model));

        /// <summary>
        /// Throws if <paramref name="context"/>'s model does not map the outbox table and its error
        /// queue table.
        /// </summary>
        /// <exception cref="InvalidOperationException">The model does not map the outbox tables.</exception>
        public static void EnsureMapped(DbContext context)
        {
            if (context.Model.FindEntityType(typeof(OutboxRecord)) is null || context.Model.FindEntityType(typeof(OutboxErrorRecord)) is null)
            {
                throw NotMapped(context.GetType());
            }
        }

        private static OutboxSql Create(IModel model)
        {
            var entity = model.FindEntityType(typeof(OutboxRecord));
            var tableName = entity?.GetTableName();
            if (entity is null || tableName is null || model.FindEntityType(typeof(OutboxErrorRecord)) is null)
            {
                throw NotMapped(null);
            }

            var schema = entity.GetSchema();
            var table = schema is null ? Quote(tableName) : $"{Quote(schema)}.{Quote(tableName)}";
            var storeObject = StoreObjectIdentifier.Table(tableName, schema);

            return new OutboxSql(table, property => Quote(entity.FindProperty(property)!.GetColumnName(storeObject)!));
        }

        private static string Quote(string identifier) => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";

        private static InvalidOperationException NotMapped(Type? contextType)
            => new($"The outbox tables are not mapped in {contextType?.Name ?? "the module's DbContext"}: call modelBuilder.AddPolochonOutbox() in its OnModelCreating, then add a migration.");
    }
}
