using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Polochon.Abstractions.Messaging;
using Polochon.Mediation;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// A throwaway database on the SQL Server named by the <c>POLOCHON_TEST_SQLSERVER</c>
    /// connection string, created with the test model (including the outbox table and its filtered
    /// indexes) and dropped afterwards. Without that variable, every test using it is skipped.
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
