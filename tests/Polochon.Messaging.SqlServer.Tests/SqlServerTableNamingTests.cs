using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Polochon.Abstractions.Messaging;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Tests that the SQL Server queues follow the database's naming conventions: table, column,
    /// index and key names given to the mappings, or changed on the model afterwards, are the ones
    /// the queues' raw SQL uses. Skipped unless <see cref="SqlServerFixture.ConnectionStringVariable"/> is set.
    /// </summary>
    public sealed partial class SqlServerTableNamingTests : IClassFixture<SqlServerFixture>, IAsyncLifetime
    {
        private readonly SqlServerFixture fixture;
        private ServiceProvider? services;

        /// <summary>Creates the tests over the shared database.</summary>
        public SqlServerTableNamingTests(SqlServerFixture fixture)
        {
            this.fixture = fixture;
        }

        /// <inheritdoc/>
        public async ValueTask InitializeAsync()
        {
            fixture.RequireSqlServer();
            string connectionString;
            await using (var context = await fixture.CreateContextAsync())
            {
                connectionString = context.Database.GetConnectionString()!;
            }

            var collection = new ServiceCollection();
            _ = collection.AddDbContextFactory<NamedTablesDbContext>(o => o.UseSqlServer(connectionString));
            _ = collection.AddDbContextFactory<ConventionDbContext>(o => o.UseSqlServer(connectionString));
            services = collection.BuildServiceProvider();

            await using var named = await CreateContextAsync();
            await CreateTablesOnceAsync(named, NamedTablesDbContext.Schema);
            _ = await named.Database.ExecuteSqlRawAsync($"DELETE FROM [{NamedTablesDbContext.Schema}].[sales_outbox]; DELETE FROM [{NamedTablesDbContext.Schema}].[sales_outbox_errors]; DELETE FROM [{NamedTablesDbContext.Schema}].[sales_inbox]; DELETE FROM [{NamedTablesDbContext.Schema}].[sales_poison];");

            await using var conventions = await services.GetRequiredService<IDbContextFactory<ConventionDbContext>>().CreateDbContextAsync();
            await CreateTablesOnceAsync(conventions, ConventionDbContext.Schema);
            _ = await conventions.Database.ExecuteSqlRawAsync($"DELETE FROM [{ConventionDbContext.Schema}].[{ModelBuilderExtensions.DefaultInboxTableName}]; DELETE FROM [{ConventionDbContext.Schema}].[{ModelBuilderExtensions.DefaultPoisonTableName}];");
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (services is not null)
            {
                await services.DisposeAsync();
            }
        }

        /// <summary>The tables get the names, columns, indexes and keys the naming options give.</summary>
        [Fact(DisplayName = "The queue tables are created with the names their naming options give")]
        public async Task TablesFollowTheNamingOptions()
        {
            await using var context = await CreateContextAsync();

            var columns = await Names(context, "SELECT c.[name] AS [Value] FROM sys.columns c WHERE c.[object_id] = OBJECT_ID(N'[named].[sales_outbox]')");
            var indexes = await Names(context, "SELECT [name] AS [Value] FROM sys.indexes WHERE [object_id] IN (OBJECT_ID(N'[named].[sales_outbox]'), OBJECT_ID(N'[named].[sales_outbox_errors]'), OBJECT_ID(N'[named].[sales_inbox]'), OBJECT_ID(N'[named].[sales_poison]')) AND [name] IS NOT NULL");
            var inboxColumns = await Names(context, "SELECT c.[name] AS [Value] FROM sys.columns c WHERE c.[object_id] = OBJECT_ID(N'[named].[sales_inbox]')");
            var filter = await Names(context, "SELECT [filter_definition] AS [Value] FROM sys.indexes WHERE [name] = N'ix_sales_outbox_pending'");

            Assert.Contains("message_type", columns);
            Assert.Contains("locked_until", columns);
            Assert.Contains("msg_id", columns);
            Assert.DoesNotContain("MessageType", columns);
            Assert.Equal(
                [
                    "ix_sales_inbox_messageid", "ix_sales_inbox_pending",
                    "ix_sales_outbox_errors_failedat", "ix_sales_outbox_errors_id",
                    "ix_sales_outbox_messageid", "ix_sales_outbox_pending", "ix_sales_outbox_processed",
                    "ix_sales_poison_failedat", "ix_sales_poison_id",
                    "pk_sales_inbox", "pk_sales_outbox", "pk_sales_outbox_errors", "pk_sales_poison",
                ],
                indexes.Order(StringComparer.Ordinal));
            Assert.Equal("([processed_at] IS NULL)", Assert.Single(filter));
            Assert.Equal(
                ["attempts", "created_at", "inbox_message_id", "last_error", "lease_id", "locked_until", "message_type", "payload", "sequence"],
                inboxColumns.Order(StringComparer.Ordinal));
        }

        /// <summary>
        /// Every raw SQL path - claim, retry, complete, statistics, abandon, dead-letter and
        /// requeue - works on the renamed tables.
        /// </summary>
        [Fact(DisplayName = "The outbox and its error queue work on renamed tables and columns")]
        public async Task QueuesWorkOnRenamedTables()
        {
            var outbox = new SqlServerOutbox<NamedTablesDbContext>(
                services!.GetRequiredService<IServiceScopeFactory>(),
                new SqlServerOutboxOptions { IdlePollInterval = TimeSpan.Zero },
                NullLogger<SqlServerOutbox<NamedTablesDbContext>>.Instance);
            await outbox.PublishMessageAsync(new OutboxTestEvent("retried"), CancellationToken.None);
            await outbox.PublishMessageAsync(new OutboxTestEvent("abandoned"), CancellationToken.None);

            await foreach (var message in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                await outbox.RetryLaterAsync(message, TimeSpan.Zero, ["billing"], CancellationToken.None);
            }

            var statistics = await outbox.GetStatisticsAsync(CancellationToken.None);
            var abandonedId = (await outbox.PeekAsync(null, 10, CancellationToken.None)).Messages[1].Id;
            var abandoned = await outbox.AbandonAsync(abandonedId, "operator", CancellationToken.None);
            await foreach (var message in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                await outbox.DeadLetterAsync(message, ["billing"], new InvalidOperationException("Gave up."), CancellationToken.None);
            }

            var errors = (await outbox.ErrorQueue.PeekAsync(null, 10, CancellationToken.None)).Messages;
            var requeued = await outbox.ErrorQueue.RequeueAsync(errors[0].Id, CancellationToken.None);
            var completed = new List<string>();
            await foreach (var message in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                completed.Add(((OutboxTestEvent)message.Message).Payload);
                await outbox.CompleteAsync(message, CancellationToken.None);
            }

            Assert.Equal(2, statistics.Count);
            Assert.Equal(1, statistics.MaxAttempt);
            Assert.Equal(AbandonOutcome.Abandoned, abandoned);
            Assert.Equal(2, errors.Count);
            Assert.All(errors, x => Assert.Equal(["billing"], x.Destinations));
            Assert.Equal(RequeueOutcome.Requeued, requeued.Outcome);
            Assert.Single(completed);
            Assert.Equal(1, await outbox.ErrorQueue.CountAsync(CancellationToken.None));
        }

        /// <summary>The poison queue works on its renamed table too.</summary>
        [Fact(DisplayName = "The poison queue works on a renamed table and columns")]
        public async Task PoisonQueueWorksOnRenamedTable()
        {
            var poison = new SqlServerPoisonQueue<NamedTablesDbContext>(
                services!.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<SqlServerPoisonQueue<NamedTablesDbContext>>.Instance);

            await poison.PublishFailedMessageAsync(new OutboxTestEvent("poison"), new InvalidOperationException("x"), CancellationToken.None);

            var message = Assert.Single((await poison.PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.Contains("poison", message.Content, StringComparison.Ordinal);
            Assert.Equal(1, await poison.PurgeAsync(null, CancellationToken.None));
        }

        /// <summary>
        /// Every raw SQL path of the inbox - claim, retry, complete, statistics, abandon, dead-letter -
        /// and its poison queue's requeue work on the renamed tables and columns.
        /// </summary>
        [Fact(DisplayName = "The inbox and its poison queue work on renamed tables and columns")]
        public async Task InboxWorksOnRenamedTables()
        {
            var (completed, statistics, abandoned, requeued, poisonCount) = await ExerciseInboxAsync<NamedTablesDbContext>(services!.GetRequiredService<IServiceScopeFactory>());

            Assert.Equal(["requeued"], completed);
            Assert.Equal(2, statistics.Count);
            Assert.Equal(1, statistics.Waiting);
            Assert.True(abandoned);
            Assert.Equal(RequeueOutcome.Requeued, requeued.Outcome);
            Assert.Equal(1, poisonCount);
        }

        /// <summary>
        /// Column names given by a naming convention (snake_case, as <c>EFCore.NamingConventions</c>
        /// gives) are the ones the inbox's raw SQL uses.
        /// </summary>
        [Fact(DisplayName = "The inbox works with snake_case columns from a naming convention")]
        public async Task InboxWorksWithANamingConvention()
        {
            await using var context = await services!.GetRequiredService<IDbContextFactory<ConventionDbContext>>().CreateDbContextAsync();
            var columns = await Names(context, $"SELECT c.[name] AS [Value] FROM sys.columns c WHERE c.[object_id] = OBJECT_ID(N'[{ConventionDbContext.Schema}].[{ModelBuilderExtensions.DefaultInboxTableName}]')");

            var (completed, statistics, abandoned, requeued, poisonCount) = await ExerciseInboxAsync<ConventionDbContext>(services!.GetRequiredService<IServiceScopeFactory>());

            Assert.Contains("locked_until", columns);
            Assert.DoesNotContain("LockedUntil", columns);
            Assert.Equal(["requeued"], completed);
            Assert.Equal(2, statistics.Count);
            Assert.True(abandoned);
            Assert.Equal(RequeueOutcome.Requeued, requeued.Outcome);
            Assert.Equal(1, poisonCount);
        }

        // Retries one message, abandons it, dead-letters another, then requeues the dead-lettered one and handles it.
        private static async Task<(List<string> Completed, QueueStatistics Statistics, bool Abandoned, RequeueResult Requeued, long PoisonCount)> ExerciseInboxAsync<TContext>(IServiceScopeFactory scopes)
            where TContext : DbContext
        {
            var inbox = new SqlServerInbox<TContext>(scopes, new SqlServerInboxOptions(), NullLogger<SqlServerInbox<TContext>>.Instance);
            var poison = new SqlServerPoisonQueue<TContext>(scopes, NullLogger<SqlServerPoisonQueue<TContext>>.Instance);
            await inbox.PublishMessageAsync(new OutboxTestEvent("abandoned"), CancellationToken.None);
            await inbox.PublishMessageAsync(new OutboxTestEvent("requeued"), CancellationToken.None);

            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                if (((OutboxTestEvent)message.Message).Payload == "abandoned")
                {
                    await message.RetryLaterAsync(new InvalidOperationException("Failed."), CancellationToken.None);
                }
                else
                {
                    await message.DeadLetterAsync(new PoisonMessageException("Invalid."), CancellationToken.None);
                }
            }

            // Only the retried message is left in the inbox; put the dead-lettered one back next to it for the statistics.
            var poisonId = Assert.Single((await poison.PeekAsync(null, 10, CancellationToken.None)).Messages).Id;
            var requeued = await poison.RequeueAsync(poisonId, inbox, CancellationToken.None);
            var statistics = await inbox.GetStatisticsAsync(CancellationToken.None);
            var abandonedId = (await inbox.PeekAsync(null, 10, CancellationToken.None)).Messages[0].Id;
            var abandoned = await inbox.AbandonAsync(abandonedId, "operator", CancellationToken.None);

            var completed = new List<string>();
            await foreach (var message in inbox.ReceiveMessagesAsync(CancellationToken.None))
            {
                completed.Add(((OutboxTestEvent)message.Message).Payload);
                await message.CompleteAsync(CancellationToken.None);
            }

            return (completed, statistics, abandoned, requeued, await poison.CountAsync(CancellationToken.None));
        }

        private static async Task CreateTablesOnceAsync(DbContext context, string schema)
        {
            var exists = await context.Database.SqlQueryRaw<int>($"SELECT COUNT(*) AS [Value] FROM sys.tables WHERE [schema_id] = SCHEMA_ID(N'{schema}')").SingleAsync();
            if (exists == 0)
            {
                await context.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
            }
        }

        private static async Task<List<string>> Names(DbContext context, string sql)
            => await context.Database.SqlQueryRaw<string>(sql).ToListAsync();

        private Task<NamedTablesDbContext> CreateContextAsync()
            => services!.GetRequiredService<IDbContextFactory<NamedTablesDbContext>>().CreateDbContextAsync();

        /// <summary>A context mapping the queues with snake_case names, as a database convention would.</summary>
        public sealed class NamedTablesDbContext : DbContext
        {
            /// <summary>The schema of the renamed tables.</summary>
            public const string Schema = "named";

            /// <summary>Creates the context with the given options.</summary>
            public NamedTablesDbContext(DbContextOptions<NamedTablesDbContext> options)
                : base(options)
            {
            }

            /// <inheritdoc/>
            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                _ = modelBuilder.AddPolochonOutbox(o =>
                {
                    o.Schema = Schema;
                    o.TableName = "sales_outbox";
                    o.ErrorTableName = "sales_outbox_errors";
                    o.ColumnName = SnakeCase;
                    o.IndexName = (table, purpose) => $"ix_{table}_{purpose.ToLowerInvariant()}";
                    o.KeyName = table => $"pk_{table}";
                });
                _ = modelBuilder.AddPolochonInbox(o =>
                {
                    o.Schema = Schema;
                    o.TableName = "sales_inbox";
                    o.PoisonTableName = "sales_poison";
                    o.ColumnName = SnakeCase;
                    o.IndexName = (table, purpose) => $"ix_{table}_{purpose.ToLowerInvariant()}";
                    o.KeyName = table => $"pk_{table}";
                });

                // Renamed after the mapping, as a convention or a later configuration would.
                _ = modelBuilder.Entity<OutboxRecord>().Property(x => x.MessageId).HasColumnName("msg_id");
                _ = modelBuilder.Entity<InboxRecord>().Property(x => x.MessageId).HasColumnName("inbox_message_id");
            }
        }

        /// <summary>A context mapping the inbox pair with default names, its columns renamed by a snake_case naming convention.</summary>
        public sealed class ConventionDbContext : DbContext
        {
            /// <summary>The schema of the tables.</summary>
            public const string Schema = "conventions";

            /// <summary>Creates the context with the given options.</summary>
            public ConventionDbContext(DbContextOptions<ConventionDbContext> options)
                : base(options)
            {
            }

            /// <inheritdoc/>
            protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
                => configurationBuilder.Conventions.Add(_ => new SnakeCaseColumnsConvention());

            /// <inheritdoc/>
            protected override void OnModelCreating(ModelBuilder modelBuilder)
                => _ = modelBuilder.HasDefaultSchema(Schema).AddPolochonInbox();
        }

        /// <summary>Names every column in snake_case unless configured explicitly, as <c>EFCore.NamingConventions</c> does.</summary>
        private sealed class SnakeCaseColumnsConvention : IModelFinalizingConvention
        {
            public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
            {
                foreach (var property in modelBuilder.Metadata.GetEntityTypes().SelectMany(x => x.GetDeclaredProperties()))
                {
                    _ = property.Builder.HasColumnName(SnakeCase(property.Name));
                }
            }
        }

        private static string SnakeCase(string name) => UpperCase().Replace(name, "_$1").TrimStart('_').ToLowerInvariant();

        [GeneratedRegex("([A-Z])")]
        private static partial Regex UpperCase();
    }
}
