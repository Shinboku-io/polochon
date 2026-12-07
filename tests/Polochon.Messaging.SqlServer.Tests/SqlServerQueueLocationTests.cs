using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Modules;
using Polochon.Persistence.SqlServer;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Tests for where the SQL Server queues say they are (<see cref="QueueLocation"/>): server, database,
    /// schema and table, read from the module's connection string without opening it - so no SQL Server
    /// is needed - and the host's refusal to start when two modules share a table.
    /// </summary>
    public sealed class SqlServerQueueLocationTests
    {
        private const string SalesDatabase = "Server=tcp:db.example.net,1433;Database=Sales;User Id=sa;Password=not-a-real-secret;Encrypt=False";
        private const string BillingDatabase = "Server=db.example.net;Database=Billing;User Id=sa;Password=not-a-real-secret;Encrypt=False";

        /// <summary>Each queue reports its server, database, schema and table - never the connection string's credentials.</summary>
        [Fact(DisplayName = "SQL Server queues report their server, database, schema and table")]
        public async Task QueuesReportTheirTable()
        {
            await using var provider = Build(p => p.Host<FirstModule>(h => h.Database(SalesDatabase).WithSqlServerQueues<OutboxTestDbContext>()));
            await Lifecycle(provider).StartAsync(CancellationToken.None);

            var locations = Module<FirstModule>(provider).GetRequiredService<IEnumerable<QueueLocation>>().ToList();

            Assert.Equal(
                [
                    new QueueLocation(ModuleQueue.Inbox, "SQL Server", "db.example.net/Sales/outbox_tests.InboxMessages"),
                    new QueueLocation(ModuleQueue.PoisonQueue, "SQL Server", "db.example.net/Sales/outbox_tests.PoisonMessages"),
                    new QueueLocation(ModuleQueue.Outbox, "SQL Server", "db.example.net/Sales/outbox_tests.OutboxMessages"),
                    new QueueLocation(ModuleQueue.OutboxErrors, "SQL Server", "db.example.net/Sales/outbox_tests.OutboxErrors"),
                ],
                locations);
            Assert.All(locations, x => Assert.DoesNotContain("secret", x.Address, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Two modules using the same tables of one database fail the host's startup, naming the table and both modules.</summary>
        [Fact(DisplayName = "Two modules sharing a SQL Server table fail the host's startup")]
        public async Task SharedTableFailsAtStartup()
        {
            await using var provider = Build(p => p
                .Host<FirstModule>(h => h.Database(SalesDatabase).WithSqlServerInbox<OutboxTestDbContext>())
                .Host<SecondModule>(h => h.Database(SalesDatabase.Replace("tcp:", string.Empty, StringComparison.Ordinal)).WithSqlServerInbox<OutboxTestDbContext>()));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => Lifecycle(provider).StartAsync(CancellationToken.None));

            Assert.Contains("SQL Server queue db.example.net/Sales/outbox_tests.InboxMessages", exception.Message, StringComparison.Ordinal);
            Assert.Contains("module 'first' (Inbox)", exception.Message, StringComparison.Ordinal);
            Assert.Contains("module 'second' (Inbox)", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>The outbox tables are checked too.</summary>
        [Fact(DisplayName = "Two modules sharing a SQL Server outbox table fail the host's startup")]
        public async Task SharedOutboxTableFailsAtStartup()
        {
            await using var provider = Build(p => p
                .Host<FirstModule>(h => h.Database(SalesDatabase).WithSqlServerOutbox<OutboxTestDbContext>())
                .Host<SecondModule>(h => h.Database(SalesDatabase).WithSqlServerOutbox<OutboxTestDbContext>()));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => Lifecycle(provider).StartAsync(CancellationToken.None));

            Assert.Contains("outbox_tests.OutboxMessages", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>The same schema and table names in two databases are two tables: the host starts.</summary>
        [Fact(DisplayName = "Modules with the same table names in different databases start")]
        public async Task SameTablesInDifferentDatabasesStart()
        {
            await using var provider = Build(p => p
                .Host<FirstModule>(h => h.Database(SalesDatabase).WithSqlServerQueues<OutboxTestDbContext>())
                .Host<SecondModule>(h => h.Database(BillingDatabase).WithSqlServerQueues<OutboxTestDbContext>()));

            await Lifecycle(provider).StartAsync(CancellationToken.None);

            Assert.Contains(
                "db.example.net/Billing/outbox_tests.InboxMessages",
                Module<SecondModule>(provider).GetRequiredService<IEnumerable<QueueLocation>>().Select(x => x.Address));
        }

        /// <summary>
        /// Two modules sharing a context type get a model each, with their own default schema: each
        /// reports, and runs its statements against, its own schema's tables.
        /// </summary>
        [Fact(DisplayName = "Two modules sharing a context type use and report their own schema's tables")]
        public async Task ModulesSharingAContextTypeUseTheirOwnTables()
        {
            await using var provider = Build(p => p
                .Host<FirstModule>(h => h.WithSqlServer<ModuleSchemaDbContext>(SalesDatabase).WithSqlServerQueues<ModuleSchemaDbContext>())
                .Host<SecondModule>(h => h.WithSqlServer<ModuleSchemaDbContext>(SalesDatabase).WithSqlServerQueues<ModuleSchemaDbContext>()));

            await Lifecycle(provider).StartAsync(CancellationToken.None);

            var first = Module<FirstModule>(provider);
            var second = Module<SecondModule>(provider);
            Assert.Contains("db.example.net/Sales/first.InboxMessages", first.GetRequiredService<IEnumerable<QueueLocation>>().Select(x => x.Address));
            Assert.Contains("db.example.net/Sales/second.InboxMessages", second.GetRequiredService<IEnumerable<QueueLocation>>().Select(x => x.Address));
            await using var firstContext = await first.GetRequiredService<IDbContextFactory<ModuleSchemaDbContext>>().CreateDbContextAsync();
            await using var secondContext = await second.GetRequiredService<IDbContextFactory<ModuleSchemaDbContext>>().CreateDbContextAsync();
            Assert.Contains("[first].[InboxMessages]", InboxSql.For<InboxRecord, PoisonRecord>(firstContext, "AddPolochonInbox").Claim, StringComparison.Ordinal);
            Assert.Contains("[second].[InboxMessages]", InboxSql.For<InboxRecord, PoisonRecord>(secondContext, "AddPolochonInbox").Claim, StringComparison.Ordinal);
            Assert.Contains("[first].[OutboxMessages]", OutboxSql.For(firstContext).Claim, StringComparison.Ordinal);
            Assert.Contains("[second].[OutboxMessages]", OutboxSql.For(secondContext).Claim, StringComparison.Ordinal);
        }

        /// <summary>
        /// When the context cannot tell where it is - it cannot be created at startup, or it is not a
        /// SQL Server context - the address names the module, so it never matches another module's.
        /// </summary>
        [Fact(DisplayName = "A queue whose context cannot be created at startup reports an address of its module's own")]
        public void UnresolvedContextReportsAnAddressOfTheModulesOwn()
        {
            var failing = new ServiceCollection();
            _ = failing.AddDbContextFactory<OutboxTestDbContext>((_, _) => throw new InvalidOperationException("No tenant outside a request."));
            using var failingProvider = failing.BuildServiceProvider();
            var inMemory = new ServiceCollection();
            _ = inMemory.AddDbContextFactory<OutboxTestDbContext>(o => o.UseInMemoryDatabase(nameof(UnresolvedContextReportsAnAddressOfTheModulesOwn)));
            using var inMemoryProvider = inMemory.BuildServiceProvider();

            var first = (QueueLocation)new SqlServerQueueLocation<OutboxTestDbContext, InboxRecord>(ModuleQueue.Inbox, "Sales").Resolve(failingProvider);
            var second = (QueueLocation)new SqlServerQueueLocation<OutboxTestDbContext, InboxRecord>(ModuleQueue.Inbox, "Billing").Resolve(inMemoryProvider);
            var none = (QueueLocation)new SqlServerQueueLocation<OutboxTestDbContext, InboxRecord>(ModuleQueue.Inbox, "Stock").Resolve(new ServiceCollection().BuildServiceProvider());

            Assert.Equal("(unresolved: module 'Sales')/InboxRecord", first.Address);
            Assert.Equal("(unresolved: module 'Billing')/InboxRecord", second.Address);
            Assert.Equal("(unresolved: module 'Stock')/InboxRecord", none.Address);
            Assert.Equal("SQL Server", first.Technology);
        }

        /// <summary>The usual spellings of one server give one address.</summary>
        [Fact(DisplayName = "Server spellings with a tcp prefix or the default port give one address")]
        public void ServerSpellingsAreNormalized()
        {
            Assert.Equal("db.example.net", SqlServerQueueLocation.Server("tcp:db.example.net,1433"));
            Assert.Equal("db.example.net", SqlServerQueueLocation.Server(" db.example.net "));
            Assert.Equal("db.example.net,1444", SqlServerQueueLocation.Server("db.example.net,1444"));
            Assert.Equal("(local)", SqlServerQueueLocation.Server(null));
        }

        private static ServiceProvider Build(Action<PolochonBuilder> configure)
        {
            var services = new ServiceCollection();
            _ = services.AddLogging();
            _ = services.AddPolochon(configure);
            return services.BuildServiceProvider();
        }

        private static IHostedService Lifecycle(IServiceProvider provider)
            => provider.GetServices<IHostedService>().Single(x => x.GetType().Name == "LifecycleService");

        private static TModule Module<TModule>(IServiceProvider provider)
            where TModule : ModuleBase
            => provider.GetServices<IModularModule>().OfType<TModule>().Single();

        private sealed class FirstModule : ModuleBase
        {
            public FirstModule()
                : base("first", [])
            {
            }
        }

        private sealed class SecondModule : ModuleBase
        {
            public SecondModule()
                : base("second", [])
            {
            }
        }
    }

    /// <summary>A context mapping both queue pairs without a default schema of its own: it gets its module's.</summary>
    public sealed class ModuleSchemaDbContext : DbContext
    {
        /// <summary>Creates the context with the given options.</summary>
        public ModuleSchemaDbContext(DbContextOptions<ModuleSchemaDbContext> options)
            : base(options)
        {
        }

        /// <inheritdoc/>
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => _ = modelBuilder.AddPolochonQueues();
    }

    /// <summary>Registers a module's context over a SQL Server database, as <c>WithSqlServer</c> would.</summary>
    internal static class QueueLocationTestExtensions
    {
        /// <summary>Gives the module an <see cref="OutboxTestDbContext"/> factory over <paramref name="connectionString"/>.</summary>
        public static IHostedModuleBuilder Database(this IHostedModuleBuilder builder, string connectionString)
            => builder.ConfigureModule((services, module, hostServices) => services.AddDbContextFactory<OutboxTestDbContext>(o => o.UseSqlServer(connectionString), ServiceLifetime.Scoped));
    }
}
