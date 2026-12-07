using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// The raw SQL statements an inbox runs against one inbox table and its poison table. Raw SQL
    /// because claiming relies on table hints EF Core cannot express: <c>UPDLOCK</c> and <c>READPAST</c>
    /// let concurrent readers each lease different rows, skipping (not waiting on) rows another reader
    /// is leasing or a writer has not committed yet. Every date comes from the database clock, so
    /// leases and retry delays hold across processes whatever their own clocks say.
    /// </summary>
    /// <remarks>
    /// Table and column names are read from the model, as they end up after the mapping's naming
    /// options and the model's naming conventions; result columns are aliased back to the property
    /// names, so the rows read keep their shape. Statements are built once per model and pair of
    /// record types: two modules sharing a context type get a model each (e.g. each its own default
    /// schema), and a model may map several inbox pairs.
    /// </remarks>
    internal sealed class InboxSql
    {
        private static readonly ConditionalWeakTable<IModel, ConcurrentDictionary<(Type Inbox, Type Poison), InboxSql>> Cache = new();

        private InboxSql(string table, string source, Func<string, string> c, string poisonTable, Func<string, string> p)
        {
            Source = source;

            var sequence = c(nameof(InboxRecordBase.Sequence));
            var messageId = c(nameof(InboxRecordBase.MessageId));
            var messageType = c(nameof(InboxRecordBase.MessageType));
            var payload = c(nameof(InboxRecordBase.Payload));
            var createdAt = c(nameof(InboxRecordBase.CreatedAt));
            var attempts = c(nameof(InboxRecordBase.Attempts));
            var leaseId = c(nameof(InboxRecordBase.LeaseId));
            var lockedUntil = c(nameof(InboxRecordBase.LockedUntil));
            var lastError = c(nameof(InboxRecordBase.LastError));

            // A row moved to the poison table: as stored, with the reason and where it came from. The
            // poison row's sequence and failure time are the table's own defaults.
            var toPoison = $"""
                OUTPUT @poisonId, deleted.{messageType}, deleted.{payload}, @error, @source, LOWER(CONVERT(nvarchar(36), deleted.{messageId})), CASE WHEN deleted.{attempts} < 1 THEN 1 ELSE deleted.{attempts} END
                INTO {poisonTable} ({p(nameof(PoisonRecordBase.Id))}, {p(nameof(PoisonRecordBase.MessageType))}, {p(nameof(PoisonRecordBase.Content))}, {p(nameof(PoisonRecordBase.Error))}, {p(nameof(PoisonRecordBase.Source))}, {p(nameof(PoisonRecordBase.SourceMessageId))}, {p(nameof(PoisonRecordBase.Attempt))})
                """;

            Claim = $"""
                WITH [batch] AS (
                    SELECT TOP (@batch) {sequence}, {messageId}, {messageType}, {payload}, {attempts}, {leaseId}, {lockedUntil}
                    FROM {table} WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE {sequence} > @after
                      AND ({lockedUntil} IS NULL OR {lockedUntil} < SYSUTCDATETIME())
                    ORDER BY {sequence}
                )
                UPDATE [batch]
                SET {leaseId} = @lease,
                    {lockedUntil} = DATEADD(second, @leaseSeconds, SYSUTCDATETIME()),
                    {attempts} = {attempts} + 1
                OUTPUT inserted.{sequence} AS [Sequence], inserted.{messageId} AS [MessageId], inserted.{messageType} AS [MessageType], inserted.{payload} AS [Payload], inserted.{attempts} AS [Attempts];
                """;

            Renew = $"""
                UPDATE {table}
                SET {lockedUntil} = DATEADD(second, @leaseSeconds, SYSUTCDATETIME())
                WHERE {sequence} BETWEEN @first AND @last AND {leaseId} = @lease;
                """;

            Complete = $"""
                DELETE FROM {table}
                WHERE {sequence} = @sequence AND {leaseId} = @lease;
                """;

            Release = $"""
                UPDATE {table}
                SET {leaseId} = NULL,
                    {lockedUntil} = CASE WHEN @delaySeconds > 0 THEN DATEADD(second, @delaySeconds, SYSUTCDATETIME()) END,
                    {attempts} = {attempts} - @undo,
                    {lastError} = COALESCE(@error, {lastError})
                WHERE {sequence} = @sequence AND {leaseId} = @lease;
                """;

            DeadLetter = $"""
                DELETE FROM {table}
                {toPoison}
                WHERE {sequence} = @sequence AND {leaseId} = @lease;
                """;

            Abandon = $"""
                DELETE FROM {table}
                {toPoison}
                WHERE {messageId} = @messageId
                  AND ({leaseId} IS NULL OR {lockedUntil} IS NULL OR {lockedUntil} < SYSUTCDATETIME());
                """;

            Statistics = $"""
                SELECT COUNT_BIG(*) AS [Count],
                       MIN({createdAt}) AS [OldestCreatedAt],
                       COUNT_BIG(CASE WHEN {lockedUntil} > SYSUTCDATETIME() THEN 1 END) AS [Waiting],
                       MAX({attempts}) AS [MaxAttempt]
                FROM {table};
                """;
        }

        /// <summary>The inbox table's schema-qualified name, recorded as the source of the rows it moves to the poison table.</summary>
        public string Source { get; }

        /// <summary>
        /// Leases up to <c>@batch</c> rows after <c>@after</c>, in sequence order, that are readable
        /// now: sets <c>@lease</c> on them for <c>@leaseSeconds</c>, counts the attempt, and returns them.
        /// </summary>
        public string Claim { get; }

        /// <summary>Extends to <c>@leaseSeconds</c> the lease <c>@lease</c> on the rows from <c>@first</c> to <c>@last</c> it still holds.</summary>
        public string Renew { get; }

        /// <summary>Deletes a leased row, once handled.</summary>
        public string Complete { get; }

        /// <summary>
        /// Gives a leased row back, readable again in <c>@delaySeconds</c> (at once when 0),
        /// recording <c>@error</c> when not null, and taking <c>@undo</c> (0 or 1) off its attempts
        /// when it was never handed out.
        /// </summary>
        public string Release { get; }

        /// <summary>
        /// Moves a leased row to the poison table, as <c>@poisonId</c> with <c>@error</c> and
        /// <c>@source</c>, in one statement.
        /// </summary>
        public string DeadLetter { get; }

        /// <summary>
        /// Moves the row <c>@messageId</c> to the poison table, as <c>DeadLetter</c> does, unless a
        /// reader holds a live lease on it.
        /// </summary>
        public string Abandon { get; }

        /// <summary>
        /// The rows' key figures: their count, the oldest creation date, how many wait for a retry or
        /// a lease to expire, and the highest attempt number.
        /// </summary>
        public string Statistics { get; }

        /// <summary>
        /// The statements for the inbox table of <typeparamref name="TInbox"/> and the poison table of
        /// <typeparamref name="TPoison"/>, as mapped in <paramref name="context"/>'s model.
        /// </summary>
        /// <exception cref="InvalidOperationException">The model does not map both tables.</exception>
        public static InboxSql For<TInbox, TPoison>(DbContext context, string mappingCall)
            where TInbox : InboxRecordBase
            where TPoison : PoisonRecordBase
            => Cache.GetValue(context.Model, static _ => new())
                .GetOrAdd((typeof(TInbox), typeof(TPoison)), static (_, state) => Create<TInbox, TPoison>(state.Model, state.ContextType, state.MappingCall), (context.Model, ContextType: context.GetType(), MappingCall: mappingCall));

        private static InboxSql Create<TInbox, TPoison>(IModel model, Type contextType, string mappingCall)
        {
            var (table, source, columns) = Table(model, typeof(TInbox), contextType, mappingCall);
            var (poisonTable, _, poisonColumns) = Table(model, typeof(TPoison), contextType, mappingCall);
            return new InboxSql(table, source, columns, poisonTable, poisonColumns);
        }

        private static (string Table, string Source, Func<string, string> Columns) Table(IModel model, Type record, Type contextType, string mappingCall)
        {
            var entity = model.FindEntityType(record);
            var tableName = entity?.GetTableName();
            if (entity is null || tableName is null)
            {
                throw NotMapped(contextType, mappingCall);
            }

            var schema = entity.GetSchema();
            var storeObject = StoreObjectIdentifier.Table(tableName, schema);
            return (
                schema is null ? Quote(tableName) : $"{Quote(schema)}.{Quote(tableName)}",
                schema is null ? tableName : $"{schema}.{tableName}",
                property => Quote(entity.FindProperty(property)!.GetColumnName(storeObject)!));
        }

        private static string Quote(string identifier) => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";

        private static InvalidOperationException NotMapped(Type contextType, string mappingCall)
            => new($"The inbox tables are not mapped in {contextType.Name}: call modelBuilder.{mappingCall}() in its OnModelCreating, then add a migration.");
    }
}
