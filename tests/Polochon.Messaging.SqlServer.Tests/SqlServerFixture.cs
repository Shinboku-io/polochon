using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Polochon.Mediation;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// A throwaway database on the SQL Server named by the <c>POLOCHON_TEST_SQLSERVER</c>
    /// connection string, created with the test model (the three queue pairs, with their indexes) and
    /// dropped afterwards. Without that variable, every test using it is skipped.
    /// </summary>
    public sealed class SqlServerFixture : IAsyncLifetime
    {
        /// <summary>The environment variable holding the SQL Server connection string.</summary>
        public const string ConnectionStringVariable = "POLOCHON_TEST_SQLSERVER";

        /// <summary>
        /// The environment variable that, set to <c>true</c>, makes a missing SQL Server a failure
        /// instead of a skip - set in CI, so these tests can never be skipped there unnoticed.
        /// </summary>
        public const string RequiredVariable = "POLOCHON_REQUIRE_SQLSERVER_TESTS";

        /// <summary>The outbox table, quoted.</summary>
        public const string Table = $"[{OutboxTestDbContext.Schema}].[{ModelBuilderExtensions.DefaultTableName}]";

        /// <summary>The outbox error queue table, schema-qualified and quoted.</summary>
        public const string ErrorTable = $"[{OutboxTestDbContext.Schema}].[{ModelBuilderExtensions.DefaultOutboxErrorTableName}]";

        /// <summary>The inbox table, schema-qualified and quoted.</summary>
        public const string InboxTable = $"[{OutboxTestDbContext.Schema}].[{ModelBuilderExtensions.DefaultInboxTableName}]";

        /// <summary>The poison queue table, schema-qualified and quoted.</summary>
        public const string PoisonTable = $"[{OutboxTestDbContext.Schema}].[{ModelBuilderExtensions.DefaultPoisonTableName}]";

        /// <summary>The worker inbox table, schema-qualified and quoted.</summary>
        public const string WorkerInboxTable = $"[{OutboxTestDbContext.Schema}].[{ModelBuilderExtensions.DefaultWorkerInboxTableName}]";

        /// <summary>The worker poison queue table, schema-qualified and quoted.</summary>
        public const string WorkerPoisonTable = $"[{OutboxTestDbContext.Schema}].[{ModelBuilderExtensions.DefaultWorkerPoisonTableName}]";

        private readonly string? serverConnectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        private readonly bool required = string.Equals(Environment.GetEnvironmentVariable(RequiredVariable), "true", StringComparison.OrdinalIgnoreCase);
        private string? connectionString;

        /// <summary>The services the tests build their outboxes and units of work from.</summary>
        public ServiceProvider Services { get; private set; } = null!;

        /// <summary>
        /// Skips the calling test when no SQL Server is configured - or fails it, when
        /// <see cref="RequiredVariable"/> says these tests must run.
        /// </summary>
        public void RequireSqlServer()
        {
            if (connectionString is not null)
            {
                return;
            }

            if (required)
            {
                Assert.Fail($"{RequiredVariable} is true but {ConnectionStringVariable} is not set: the SQL Server outbox tests must run here.");
            }

            Assert.Skip($"Set {ConnectionStringVariable} to a SQL Server connection string to run the SQL Server outbox tests.");
        }

        /// <summary>Creates an outbox over the test database.</summary>
        public SqlServerOutbox<OutboxTestDbContext> CreateOutbox(SqlServerOutboxOptions options, TimeProvider? timeProvider = null)
            => new(
                Services.GetRequiredService<IServiceScopeFactory>(),
                options,
                NullLogger<SqlServerOutbox<OutboxTestDbContext>>.Instance,
                timeProvider);

        /// <summary>The test database's connection string, once created.</summary>
        public string ConnectionString => connectionString ?? throw new InvalidOperationException("No SQL Server is configured.");

        /// <summary>Creates an inbox over the test database.</summary>
        public SqlServerInbox<OutboxTestDbContext> CreateInbox(SqlServerInboxOptions? options = null)
            => new(
                Services.GetRequiredService<IServiceScopeFactory>(),
                options ?? new SqlServerInboxOptions(),
                NullLogger<SqlServerInbox<OutboxTestDbContext>>.Instance);

        /// <summary>Creates the inbox's poison queue over the test database.</summary>
        public SqlServerPoisonQueue<OutboxTestDbContext> CreatePoisonQueue()
            => new(Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqlServerPoisonQueue<OutboxTestDbContext>>.Instance);

        /// <summary>Reads every inbox row, in sequence order, untracked.</summary>
        public async Task<List<InboxRecord>> ReadInboxRowsAsync()
        {
            await using var context = await CreateContextAsync();
            return await context.Inbox.AsNoTracking().OrderBy(x => x.Sequence).ToListAsync();
        }

        /// <summary>Reads every poison queue row, in sequence order, untracked.</summary>
        public async Task<List<PoisonRecord>> ReadPoisonRowsAsync()
        {
            await using var context = await CreateContextAsync();
            return await context.Errors.AsNoTracking().OrderBy(x => x.Sequence).ToListAsync();
        }

        /// <summary>Runs <paramref name="sql"/> against the test database.</summary>
        public async Task<int> ExecuteAsync(string sql)
        {
            await using var context = await CreateContextAsync();
            return await context.Database.ExecuteSqlRawAsync(sql);
        }

        /// <summary>Reads every outbox error queue row, in sequence order, untracked.</summary>
        public async Task<List<OutboxErrorRecord>> ReadErrorRowsAsync()
        {
            await using var context = await CreateContextAsync();
            return await context.Set<OutboxErrorRecord>().AsNoTracking().OrderBy(x => x.Sequence).ToListAsync();
        }

        /// <summary>Creates a context over the test database.</summary>
        public Task<OutboxTestDbContext> CreateContextAsync()
            => Services.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>().CreateDbContextAsync();

        /// <summary>Reads every outbox row, in sequence order, untracked.</summary>
        public async Task<List<OutboxRecord>> ReadRowsAsync()
        {
            await using var context = await CreateContextAsync();
            return await context.Outbox.AsNoTracking().OrderBy(x => x.Sequence).ToListAsync();
        }

        /// <inheritdoc/>
        public async ValueTask InitializeAsync()
        {
            if (string.IsNullOrWhiteSpace(serverConnectionString))
            {
                return;
            }

            connectionString = new SqlConnectionStringBuilder(serverConnectionString)
            {
                InitialCatalog = $"PolochonOutboxTests_{Guid.NewGuid():N}",
                TrustServerCertificate = true,
            }.ConnectionString;

            var services = new ServiceCollection();
            _ = services.AddDbContextFactory<OutboxTestDbContext>(o => o.UseSqlServer(connectionString));
            _ = services.AddDispatcher(Type.EmptyTypes);
            Services = services.BuildServiceProvider();

            await using var context = await CreateContextAsync();
            _ = await context.Database.EnsureCreatedAsync();
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (connectionString is null)
            {
                return;
            }

            await using (var context = await CreateContextAsync())
            {
                _ = await context.Database.EnsureDeletedAsync();
            }

            await Services.DisposeAsync();
        }
    }
}
