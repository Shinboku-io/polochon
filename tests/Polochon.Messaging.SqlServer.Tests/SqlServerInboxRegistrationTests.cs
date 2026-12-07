using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Modules;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Tests for <c>WithSqlServerInbox</c>, <c>WithSqlServerQueues</c>, the inbox's options and its
    /// mapping (<see cref="ModelBuilderExtensions.AddPolochonInbox"/>) - none of which need a SQL Server.
    /// </summary>
    public sealed class SqlServerInboxRegistrationTests
    {
        /// <summary>A local module's inbox and poison queue both become the SQL Server pair, and their monitors.</summary>
        [Fact(DisplayName = "WithSqlServerInbox gives a local module the SQL Server inbox pair")]
        public async Task WithSqlServerInboxGivesALocalModuleThePair()
        {
            await using var provider = Build(p => p.Host<OutboxTestModule>(h => h.WithSqlServerInbox<OutboxTestDbContext>()));
            var module = await StartAsync<OutboxTestModule>(provider);

            AssertSqlServerInboxPair(module);
        }

        /// <summary>A declaration ends with the SQL Server inbox pair, which passes the durable declaration check.</summary>
        [Fact(DisplayName = "WithSqlServerInbox ends a declaration with the SQL Server inbox pair")]
        public async Task WithSqlServerInboxEndsADeclaration()
        {
            await using var provider = Build(p => p
                .Declare<OutboxTestModule>(m => m.WithSqlServerInbox<OutboxTestDbContext>())
                .Host<OutboxTestModule>());
            var module = await StartAsync<OutboxTestModule>(provider);

            AssertSqlServerInboxPair(module);
        }

        /// <summary>Both pairs are registered, each queue reporting where it is.</summary>
        [Fact(DisplayName = "WithSqlServerQueues registers both SQL Server pairs and their locations")]
        public async Task WithSqlServerQueuesRegistersBothPairs()
        {
            await using var provider = Build(p => p
                .Declare<OutboxTestModule>(m => m.WithSqlServerQueues<OutboxTestDbContext>())
                .Host<OutboxTestModule>());
            var module = await StartAsync<OutboxTestModule>(provider);

            AssertSqlServerInboxPair(module);
            _ = Assert.IsType<SqlServerOutbox<OutboxTestDbContext>>(module.GetRequiredService<IOutbox>());
            var locations = module.GetRequiredService<IEnumerable<QueueLocation>>().ToList();
            Assert.Equal([ModuleQueue.Inbox, ModuleQueue.PoisonQueue, ModuleQueue.Outbox, ModuleQueue.OutboxErrors], locations.Select(x => x.Queue));
            Assert.All(locations, x => Assert.Equal("SQL Server", x.Technology));
        }

        /// <summary>A local module gets both pairs from its host builder too.</summary>
        [Fact(DisplayName = "WithSqlServerQueues on a host builder registers both SQL Server pairs")]
        public async Task WithSqlServerQueuesOnAHostBuilder()
        {
            await using var provider = Build(p => p.Host<OutboxTestModule>(h => h.WithSqlServerQueues<OutboxTestDbContext>()));
            var module = await StartAsync<OutboxTestModule>(provider);

            AssertSqlServerInboxPair(module);
            _ = Assert.IsType<SqlServerOutbox<OutboxTestDbContext>>(module.GetRequiredService<IOutbox>());
        }

        /// <summary>Invalid inbox options fail at registration, not when the inbox is first used.</summary>
        /// <param name="invalid">The option made invalid.</param>
        [Theory(DisplayName = "WithSqlServerInbox rejects invalid options at registration")]
        [InlineData(nameof(SqlServerInboxOptions.LeaseDuration))]
        [InlineData(nameof(SqlServerInboxOptions.RetryDelay))]
        [InlineData(nameof(SqlServerInboxOptions.UnknownTypeRetryDelay))]
        [InlineData(nameof(SqlServerInboxOptions.ClaimBatchSize))]
        [InlineData(nameof(SqlServerInboxOptions.AttemptWarningThreshold))]
        public void WithSqlServerInboxRejectsInvalidOptions(string invalid)
        {
            var options = invalid switch
            {
                nameof(SqlServerInboxOptions.LeaseDuration) => new SqlServerInboxOptions { LeaseDuration = TimeSpan.FromMilliseconds(1500) },
                nameof(SqlServerInboxOptions.RetryDelay) => new SqlServerInboxOptions { RetryDelay = TimeSpan.Zero },
                nameof(SqlServerInboxOptions.UnknownTypeRetryDelay) => new SqlServerInboxOptions { UnknownTypeRetryDelay = TimeSpan.FromSeconds(-1) },
                nameof(SqlServerInboxOptions.ClaimBatchSize) => new SqlServerInboxOptions { ClaimBatchSize = 0 },
                _ => new SqlServerInboxOptions { AttemptWarningThreshold = 0 },
            };

            var declared = Assert.Throws<ArgumentOutOfRangeException>(
                () => new ServiceCollection().AddPolochon(p => p.Declare<OutboxTestModule>(m => m.WithSqlServerInbox<OutboxTestDbContext>(options))));
            var hosted = Assert.Throws<ArgumentOutOfRangeException>(
                () => new ServiceCollection().AddPolochon(p => p.Host<OutboxTestModule>(h => h.WithSqlServerInbox<OutboxTestDbContext>(options))));

            Assert.Equal(invalid, declared.ParamName);
            Assert.Equal(invalid, hosted.ParamName);
        }

        /// <summary>Invalid outbox options given to <c>WithSqlServerQueues</c> fail at registration too.</summary>
        [Fact(DisplayName = "WithSqlServerQueues rejects invalid outbox options at registration")]
        public void WithSqlServerQueuesRejectsInvalidOutboxOptions()
        {
            var exception = Assert.Throws<ArgumentOutOfRangeException>(
                () => new ServiceCollection().AddPolochon(p => p.Declare<OutboxTestModule>(m => m.WithSqlServerQueues<OutboxTestDbContext>(new SqlServerOutboxOptions { ClaimBatchSize = 0 }))));

            Assert.Equal(nameof(SqlServerOutboxOptions.ClaimBatchSize), exception.ParamName);
        }

        /// <summary>The documented defaults.</summary>
        [Fact(DisplayName = "The inbox options have the documented defaults")]
        public void InboxOptionsHaveTheDocumentedDefaults()
        {
            var options = new SqlServerInboxOptions();

            Assert.Equal(TimeSpan.FromMinutes(1), options.LeaseDuration);
            Assert.Equal(TimeSpan.FromMinutes(30), options.RetryDelay);
            Assert.Equal(TimeSpan.FromMinutes(5), options.UnknownTypeRetryDelay);
            Assert.Equal(10, options.ClaimBatchSize);
            Assert.Equal(5, options.AttemptWarningThreshold);
            Assert.False(options.IncludePayloadInValidationErrors);
            Assert.Null(options.SerializerOptions);
        }

        /// <summary>A module whose context does not map the inbox tables fails at initialization, saying how to fix it.</summary>
        [Fact(DisplayName = "WithSqlServerInbox on a context without the inbox tables fails the module's initialization")]
        public async Task InboxWithoutMappingFailsAtStartup()
        {
            await using var provider = Build(p => p.Host<UnmappedInboxModule>(h => h.WithSqlServerInbox<UnmappedDbContext>()));
            var module = provider.GetServices<IModularModule>().OfType<UnmappedInboxModule>().Single();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => module.InitializeAsync());

            Assert.Contains("AddPolochonInbox()", exception.Message, StringComparison.Ordinal);
            Assert.Contains(nameof(UnmappedDbContext), exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A declared worker inbox becomes the SQL Server pair, as keyed services, with its locations.</summary>
        [Fact(DisplayName = "WithSqlServerInbox on a worker declaration registers the keyed SQL Server worker pair")]
        public async Task WithSqlServerInboxOnAWorkerDeclaration()
        {
            await using var provider = Build(p => p
                .Declare<OutboxTestModule>(m => m.WithSqlServerQueues<OutboxTestDbContext>().WithWorker(w => w.WithSqlServerInbox<OutboxTestDbContext>()))
                .Host<OutboxTestModule>(h => h.WithoutInboxProcessing()));
            var module = await StartAsync<OutboxTestModule>(provider);

            var workerInbox = module.ServiceProvider.GetRequiredKeyedService<IInbox>(PolochonQueueKeys.Worker);
            var workerPoison = module.ServiceProvider.GetRequiredKeyedService<IPoisonQueue>(PolochonQueueKeys.Worker);
            Assert.StartsWith("SqlServerInboxCore", workerInbox.GetType().Name, StringComparison.Ordinal);
            Assert.StartsWith("SqlServerPoisonQueueCore", workerPoison.GetType().Name, StringComparison.Ordinal);
            Assert.Same(workerInbox, module.ServiceProvider.GetRequiredKeyedService<IInboxMonitor>(PolochonQueueKeys.Worker));
            Assert.Same(workerPoison, module.ServiceProvider.GetRequiredKeyedService<IPoisonQueueMonitor>(PolochonQueueKeys.Worker));
            AssertSqlServerInboxPair(module);
            var locations = module.GetRequiredService<IEnumerable<QueueLocation>>().ToList();
            Assert.Equal(
                [ModuleQueue.Inbox, ModuleQueue.PoisonQueue, ModuleQueue.Outbox, ModuleQueue.OutboxErrors, ModuleQueue.WorkerInbox, ModuleQueue.WorkerPoisonQueue],
                locations.Select(x => x.Queue));
            Assert.All(locations, x => Assert.Equal("SQL Server", x.Technology));
        }

        /// <summary>A worker inbox over a context without the worker tables fails at initialization, saying how to fix it.</summary>
        [Fact(DisplayName = "A SQL Server worker inbox on a context without its tables fails the module's initialization")]
        public async Task WorkerInboxWithoutMappingFailsAtStartup()
        {
            await using var provider = Build(p => p
                .Declare<UnmappedInboxModule>(m => m.WithWorker(w => w.WithSqlServerInbox<UnmappedDbContext>()))
                .Host<UnmappedInboxModule>(h => h.WithoutInboxProcessing()));
            var module = provider.GetServices<IModularModule>().OfType<UnmappedInboxModule>().Single();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => module.InitializeAsync());

            Assert.Contains("AddPolochonWorkerInbox()", exception.Message, StringComparison.Ordinal);
            Assert.Contains("worker inbox", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>Invalid worker inbox options fail at registration.</summary>
        [Fact(DisplayName = "WithSqlServerInbox on a worker declaration rejects invalid options at registration")]
        public void WorkerInboxRejectsInvalidOptions()
        {
            var exception = Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddPolochon(p => p
                .Declare<OutboxTestModule>(m => m.WithWorker(w => w.WithSqlServerInbox<OutboxTestDbContext>(new SqlServerInboxOptions { ClaimBatchSize = 0 })))));

            Assert.Equal(nameof(SqlServerInboxOptions.ClaimBatchSize), exception.ParamName);
        }

        /// <summary>The worker inbox tables are named <c>WorkerMessages</c> and <c>WorkerPoisonMessages</c> by default, and renamed by the options.</summary>
        [Fact(DisplayName = "AddPolochonWorkerInbox maps the worker tables with their default or given names")]
        public void AddPolochonWorkerInboxMapsTheWorkerTables()
        {
            var defaults = new ModelBuilder();
            _ = defaults.AddPolochonWorkerInbox();
            var named = new ModelBuilder();
            _ = named.AddPolochonWorkerInbox(t =>
            {
                t.TableName = "jobs";
                t.PoisonTableName = "jobs_failed";
                t.Schema = "work";
            });

            Assert.Equal(ModelBuilderExtensions.DefaultWorkerInboxTableName, defaults.Model.FindEntityType(typeof(WorkerInboxRecord))!.GetTableName());
            Assert.Equal(ModelBuilderExtensions.DefaultWorkerPoisonTableName, defaults.Model.FindEntityType(typeof(WorkerPoisonRecord))!.GetTableName());
            Assert.Equal("jobs", named.Model.FindEntityType(typeof(WorkerInboxRecord))!.GetTableName());
            Assert.Equal("work", named.Model.FindEntityType(typeof(WorkerPoisonRecord))!.GetSchema());
            Assert.Null(defaults.Model.FindEntityType(typeof(InboxRecord)));
            _ = Assert.Throws<ArgumentException>(() => new ModelBuilder().AddPolochonWorkerInbox(t => t.PoisonTableName = t.TableName));
            _ = Assert.Throws<ArgumentNullException>(() => ((ModelBuilder)null!).AddPolochonWorkerInbox());
        }

        /// <summary>
        /// A context that cannot be created at startup (e.g. its connection string is resolved per
        /// request) is not checked: the module starts, and its queues report an address of its own.
        /// </summary>
        [Fact(DisplayName = "A context that cannot be created at startup does not fail the module's initialization")]
        public async Task ContextThatCannotBeCreatedAtStartupIsNotChecked()
        {
            await using var provider = Build(p => p.Host<PerTenantModule>(h => h.WithSqlServerQueues<OutboxTestDbContext>()));
            var module = await StartAsync<PerTenantModule>(provider);

            Assert.All(
                module.GetRequiredService<IEnumerable<QueueLocation>>(),
                x => Assert.StartsWith("(unresolved: module 'per-tenant')/", x.Address, StringComparison.Ordinal));
        }

        /// <summary>The inbox fails with the same advice when its tables are not mapped and it is used directly.</summary>
        [Fact(DisplayName = "An inbox over a context without its tables says to call AddPolochonInbox")]
        public async Task InboxUsedWithoutMappingSaysHowToFixIt()
        {
            var services = new ServiceCollection();
            _ = services.AddDbContextFactory<UnmappedDbContext>(o => o.UseInMemoryDatabase(nameof(InboxUsedWithoutMappingSaysHowToFixIt)));
            await using var provider = services.BuildServiceProvider();
            var inbox = new SqlServerInbox<UnmappedDbContext>(
                provider.GetRequiredService<IServiceScopeFactory>(),
                new SqlServerInboxOptions(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SqlServerInbox<UnmappedDbContext>>.Instance);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => inbox.CountAsync(CancellationToken.None).AsTask());

            Assert.Contains("AddPolochonInbox()", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>AddPolochonQueues maps the four tables with their default names.</summary>
        [Fact(DisplayName = "AddPolochonQueues maps both pairs with their default names")]
        public async Task AddPolochonQueuesMapsBothPairs()
        {
            var services = new ServiceCollection();
            _ = services.AddDbContextFactory<OutboxTestDbContext>(o => o.UseInMemoryDatabase(nameof(AddPolochonQueuesMapsBothPairs)));
            await using var provider = services.BuildServiceProvider();
            await using var context = await provider.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>().CreateDbContextAsync();

            Assert.Equal(
                [ModelBuilderExtensions.DefaultTableName, ModelBuilderExtensions.DefaultOutboxErrorTableName, ModelBuilderExtensions.DefaultInboxTableName, ModelBuilderExtensions.DefaultPoisonTableName],
                new[] { typeof(OutboxRecord), typeof(OutboxErrorRecord), typeof(InboxRecord), typeof(PoisonRecord) }.Select(x => context.Model.FindEntityType(x)!.GetTableName()));
        }

        /// <summary>The inbox and its poison queue need two tables.</summary>
        [Fact(DisplayName = "AddPolochonInbox refuses one table for the inbox and its poison queue")]
        public void AddPolochonInboxRefusesOneTableForBoth()
        {
            var modelBuilder = new ModelBuilder();

            _ = Assert.Throws<ArgumentException>(() => modelBuilder.AddPolochonInbox(o => o.PoisonTableName = o.TableName.ToUpperInvariant()));
            _ = Assert.Throws<ArgumentException>(() => modelBuilder.AddPolochonInbox(o => o.TableName = " "));
            _ = Assert.Throws<ArgumentException>(() => modelBuilder.AddPolochonInbox(o => o.Schema = string.Empty));
        }

        private static void AssertSqlServerInboxPair(ModuleBase module)
        {
            var inbox = Assert.IsType<SqlServerInbox<OutboxTestDbContext>>(module.GetRequiredService<IInbox>());
            Assert.Same(inbox, module.GetRequiredService<IInboxWriter>());
            Assert.Same(inbox, module.GetRequiredService<IInboxReader>());
            Assert.Same(inbox, module.GetRequiredService<IInboxMonitor>());
            var poison = Assert.IsType<SqlServerPoisonQueue<OutboxTestDbContext>>(module.GetRequiredService<IPoisonQueue>());
            Assert.Same(poison, module.GetRequiredService<IPoisonQueueMonitor>());
        }

        private static ServiceProvider Build(Action<PolochonBuilder> configure)
        {
            var services = new ServiceCollection();
            _ = services.AddLogging();
            _ = services.AddPolochon(configure);
            return services.BuildServiceProvider();
        }

        private static async Task<TModule> StartAsync<TModule>(IServiceProvider provider)
            where TModule : ModuleBase
        {
            var module = provider.GetServices<IModularModule>().OfType<TModule>().Single();
            await module.InitializeAsync();
            return module;
        }

        /// <summary>A module whose context's connection string is only known within a request.</summary>
        private sealed class PerTenantModule : ModuleBase
        {
            public PerTenantModule()
                : base("per-tenant", [])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
                => services.AddDbContextFactory<OutboxTestDbContext>((_, _) => throw new InvalidOperationException("No tenant outside a request."), ServiceLifetime.Scoped);
        }

        /// <summary>A module whose context maps no queue table.</summary>
        private sealed class UnmappedInboxModule : ModuleBase
        {
            public UnmappedInboxModule()
                : base("unmapped-inbox", [])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
                => services.AddDbContextFactory<UnmappedDbContext>(options => options.UseInMemoryDatabase("unmapped-inbox-module"), ServiceLifetime.Scoped);
        }
    }
}
