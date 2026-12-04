using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Mediation;
using Polochon.Modules;
using Polochon.Persistence;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Tests for <see cref="ServiceRegister.WithSqlServerOutbox{TContext}(IHostedModuleBuilder, SqlServerOutboxOptions?)"/>, option validation, and the
    /// transactional write path - none of which need a SQL Server.
    /// </summary>
    public sealed class ServiceRegisterTests
    {
        /// <summary>The module's outbox, writer and reader all become the same SQL Server outbox.</summary>
        [Fact]
        public async Task WithSqlServerOutbox_ReplacesTheModulesInMemoryOutbox()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p.Host<OutboxTestModule>(h => h.WithSqlServerOutbox<OutboxTestDbContext>()));

            await using var provider = services.BuildServiceProvider();
            var module = (OutboxTestModule)provider.GetRequiredService<IModularModule>();
            await module.InitializeAsync();

            var outbox = Assert.IsType<SqlServerOutbox<OutboxTestDbContext>>(module.GetRequiredService<IOutbox>());
            Assert.Same(outbox, module.GetRequiredService<IOutboxWriter>());
            Assert.Same(outbox, module.GetRequiredService<IOutboxReader>());
            Assert.Same(outbox, module.Outbox);
        }

        /// <summary>Invalid options fail at registration, not when the outbox is first used.</summary>
        [Theory]
        [InlineData(nameof(SqlServerOutboxOptions.LeaseDuration))]
        [InlineData(nameof(SqlServerOutboxOptions.Retention))]
        [InlineData(nameof(SqlServerOutboxOptions.CleanupInterval))]
        [InlineData(nameof(SqlServerOutboxOptions.IdlePollInterval))]
        [InlineData(nameof(SqlServerOutboxOptions.CleanupBatchSize))]
        [InlineData(nameof(SqlServerOutboxOptions.ClaimBatchSize))]
        [InlineData(nameof(SqlServerOutboxOptions.UnknownTypeRetryDelay))]
        public void WithSqlServerOutbox_RejectsInvalidOptions(string invalid)
        {
            var options = invalid switch
            {
                nameof(SqlServerOutboxOptions.LeaseDuration) => new SqlServerOutboxOptions { LeaseDuration = TimeSpan.FromMilliseconds(1500) },
                nameof(SqlServerOutboxOptions.Retention) => new SqlServerOutboxOptions { Retention = TimeSpan.FromSeconds(-1) },
                nameof(SqlServerOutboxOptions.CleanupInterval) => new SqlServerOutboxOptions { CleanupInterval = TimeSpan.Zero },
                nameof(SqlServerOutboxOptions.IdlePollInterval) => new SqlServerOutboxOptions { IdlePollInterval = TimeSpan.FromSeconds(-1) },
                nameof(SqlServerOutboxOptions.CleanupBatchSize) => new SqlServerOutboxOptions { CleanupBatchSize = 0 },
                nameof(SqlServerOutboxOptions.ClaimBatchSize) => new SqlServerOutboxOptions { ClaimBatchSize = 0 },
                _ => new SqlServerOutboxOptions { UnknownTypeRetryDelay = TimeSpan.Zero },
            };

            var services = new ServiceCollection();

            var exception = Assert.Throws<ArgumentOutOfRangeException>(
                () => services.AddPolochon(p => p.Host<OutboxTestModule>(h => h.WithSqlServerOutbox<OutboxTestDbContext>(options))));
            Assert.Equal(invalid, exception.ParamName);
        }

        /// <summary>The documented defaults.</summary>
        [Fact]
        public void Options_HaveTheDocumentedDefaults()
        {
            var options = new SqlServerOutboxOptions();

            Assert.Equal(TimeSpan.FromMinutes(5), options.LeaseDuration);
            Assert.Equal(TimeSpan.FromDays(1), options.Retention);
            Assert.Equal(TimeSpan.FromMinutes(5), options.CleanupInterval);
            Assert.Equal(TimeSpan.FromSeconds(10), options.IdlePollInterval);
            Assert.Equal(500, options.CleanupBatchSize);
            Assert.Equal(50, options.ClaimBatchSize);
            Assert.Equal(TimeSpan.FromMinutes(5), options.UnknownTypeRetryDelay);
            Assert.False(options.IncludePayloadInValidationErrors);
        }

        /// <summary>
        /// <c>WithSqlServerPoisonQueue</c> makes the module's error queue a <see cref="SqlServerPoisonQueue{TContext}"/>,
        /// also resolved as its monitor.
        /// </summary>
        [Fact(DisplayName = "WithSqlServerPoisonQueue makes the module's error queue and its monitor the SQL Server error queue")]
        public async Task WithSqlServerErrorQueueRegistersErrorQueueAndMonitor()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            _ = services.AddPolochon(p => p.Host<OutboxTestModule>(h => h.WithSqlServerPoisonQueue<OutboxTestDbContext>()));
            await using var provider = services.BuildServiceProvider();
            var module = provider.GetServices<IModularModule>().OfType<OutboxTestModule>().Single();
            await module.InitializeAsync();

            var errorQueue = Assert.IsType<SqlServerPoisonQueue<OutboxTestDbContext>>(module.GetRequiredService<IPoisonQueue>());
            Assert.Same(errorQueue, module.GetRequiredService<IPoisonQueueMonitor>());
        }

        /// <summary>A module whose context does not map the outbox table fails at initialization, saying how to fix it.</summary>
        [Fact(DisplayName = "WithSqlServerOutbox on a context without the outbox table fails the module's initialization")]
        public async Task OutboxWithoutMappingFailsAtStartup()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            _ = services.AddPolochon(p => p.Host<UnmappedModule>(h => h.WithSqlServerOutbox<UnmappedDbContext>()));
            await using var provider = services.BuildServiceProvider();
            var module = provider.GetServices<IModularModule>().OfType<UnmappedModule>().Single();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => module.InitializeAsync());

            Assert.Contains("AddPolochonOutbox()", exception.Message, StringComparison.Ordinal);
            Assert.Contains(nameof(UnmappedDbContext), exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A module whose context does not map the error queue table fails at initialization, saying how to fix it.</summary>
        [Fact(DisplayName = "WithSqlServerPoisonQueue on a context without the error table fails the module's initialization")]
        public async Task ErrorQueueWithoutMappingFailsAtStartup()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            _ = services.AddPolochon(p => p.Host<UnmappedModule>(h => h.WithSqlServerPoisonQueue<UnmappedDbContext>()));
            await using var provider = services.BuildServiceProvider();
            var module = provider.GetServices<IModularModule>().OfType<UnmappedModule>().Single();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => module.InitializeAsync());

            Assert.Contains("AddPolochonPoisonQueue()", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A module without any persistence for the context fails at initialization, saying what to register.</summary>
        [Fact(DisplayName = "WithSqlServerOutbox without the context's persistence fails the module's initialization")]
        public async Task OutboxWithoutPersistenceFailsAtStartup()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            _ = services.AddPolochon(p => p.Host<NoPersistenceModule>(h => h.WithSqlServerOutbox<OutboxTestDbContext>()));
            await using var provider = services.BuildServiceProvider();
            var module = provider.GetServices<IModularModule>().OfType<NoPersistenceModule>().Single();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => module.InitializeAsync());

            Assert.Contains("IDbContextFactory<OutboxTestDbContext>", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>The outbox registered by <c>WithSqlServerOutbox</c> is also the module's outbox monitor.</summary>
        [Fact(DisplayName = "WithSqlServerOutbox also makes the SQL Server outbox the module's outbox monitor")]
        public async Task WithSqlServerOutboxRegistersMonitor()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            _ = services.AddPolochon(p => p.Host<OutboxTestModule>(h => h.WithSqlServerOutbox<OutboxTestDbContext>()));
            await using var provider = services.BuildServiceProvider();
            var module = provider.GetServices<IModularModule>().OfType<OutboxTestModule>().Single();
            await module.InitializeAsync();

            Assert.Same(module.GetRequiredService<IOutbox>(), module.GetRequiredService<IOutboxMonitor>());
        }

        /// <summary>
        /// A unit of work saves its integration events as outbox rows in the same SaveChanges as
        /// its changes, and never publishes them after the commit.
        /// </summary>
        [Fact]
        public async Task UnitOfWork_SavesIntegrationEvents_AsOutboxRows_WithItsChanges()
        {
            using var provider = CreateInMemoryProvider(nameof(UnitOfWork_SavesIntegrationEvents_AsOutboxRows_WithItsChanges));
            var outbox = CreateOutbox(provider);
            var contextFactory = provider.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>();

            await using (var unitOfWork = new UnitOfWork<OutboxTestDbContext>(contextFactory, outbox, provider.GetRequiredService<INotificationPublisher>()))
            {
                var aggregate = new OutboxTestAggregate();
                aggregate.Raise(new OutboxTestEvent("first"));
                aggregate.Raise(new OutboxTestEvent("second"));
                unitOfWork.Context.Aggregates.Add(aggregate);

                await unitOfWork.CommitAsync();
            }

            await using var context = await contextFactory.CreateDbContextAsync();
            Assert.Single(await context.Aggregates.ToListAsync());
            var rows = await context.Outbox.OrderBy(x => x.Sequence).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row =>
            {
                Assert.Equal($"{typeof(OutboxTestEvent).FullName}, {typeof(OutboxTestEvent).Assembly.GetName().Name}", row.MessageType);
                Assert.NotEqual(Guid.Empty, row.MessageId);
                Assert.Null(row.ProcessedAt);
                Assert.Equal(0, row.Attempts);
            });
            Assert.Contains("\"first\"", rows[0].Payload, StringComparison.Ordinal);
            Assert.Contains("\"second\"", rows[1].Payload, StringComparison.Ordinal);
        }

        /// <summary>A context that does not map the outbox table is rejected with a clear message.</summary>
        [Fact]
        public async Task AddToContext_WhenTheTableIsNotMapped_Throws()
        {
            var services = new ServiceCollection();
            _ = services.AddDbContextFactory<OutboxTestDbContext>(o => o.UseInMemoryDatabase(nameof(AddToContext_WhenTheTableIsNotMapped_Throws)));
            _ = services.AddDbContextFactory<UnmappedDbContext>(o => o.UseInMemoryDatabase(nameof(AddToContext_WhenTheTableIsNotMapped_Throws)));
            await using var provider = services.BuildServiceProvider();
            var outbox = new SqlServerOutbox<UnmappedDbContext>(
                provider.GetRequiredService<IServiceScopeFactory>(),
                new SqlServerOutboxOptions(),
                NullLogger<SqlServerOutbox<UnmappedDbContext>>.Instance);
            await using var context = await provider.GetRequiredService<IDbContextFactory<UnmappedDbContext>>().CreateDbContextAsync();

            var exception = Assert.Throws<InvalidOperationException>(() => outbox.AddToContext(context, [new OutboxTestEvent("x")]));
            Assert.Contains("AddPolochonOutbox", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>Rows added to another context's table would never be relayed: rejected.</summary>
        [Fact]
        public async Task AddToContext_WithAnotherContextType_Throws()
        {
            var services = new ServiceCollection();
            _ = services.AddDbContextFactory<UnmappedDbContext>(o => o.UseInMemoryDatabase(nameof(AddToContext_WithAnotherContextType_Throws)));
            await using var provider = services.BuildServiceProvider();
            var outbox = CreateOutbox(provider);
            await using var context = await provider.GetRequiredService<IDbContextFactory<UnmappedDbContext>>().CreateDbContextAsync();

            _ = Assert.Throws<InvalidOperationException>(() => outbox.AddToContext(context, [new OutboxTestEvent("x")]));
        }

        /// <summary>Only messages this outbox read can be settled by it.</summary>
        [Fact]
        public async Task CompleteAsync_WithAMessageFromAnotherOutbox_Throws()
        {
            using var provider = CreateInMemoryProvider(nameof(CompleteAsync_WithAMessageFromAnotherOutbox_Throws));
            var outbox = CreateOutbox(provider);

            _ = await Assert.ThrowsAsync<ArgumentException>(
                () => outbox.CompleteAsync(new OutboxMessage(Guid.NewGuid(), new OutboxTestEvent("x"), 1), CancellationToken.None).AsTask());
        }

        private static ServiceProvider CreateInMemoryProvider(string databaseName)
        {
            var services = new ServiceCollection();
            _ = services.AddDbContextFactory<OutboxTestDbContext>(o => o.UseInMemoryDatabase(databaseName));
            _ = services.AddDispatcher(Type.EmptyTypes);
            return services.BuildServiceProvider();
        }

        private static SqlServerOutbox<OutboxTestDbContext> CreateOutbox(IServiceProvider provider)
            => new(
                provider.GetRequiredService<IServiceScopeFactory>(),
                new SqlServerOutboxOptions(),
                NullLogger<SqlServerOutbox<OutboxTestDbContext>>.Instance);

        /// <summary>A module whose context maps neither messaging table.</summary>
        private sealed class UnmappedModule : ModuleBase
        {
            public UnmappedModule()
                : base("unmapped", [typeof(UnmappedModule).Assembly])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
                => services.AddDbContextFactory<UnmappedDbContext>(options => options.UseInMemoryDatabase("unmapped-module"), ServiceLifetime.Scoped);
        }

        /// <summary>A module without any persistence.</summary>
        private sealed class NoPersistenceModule : ModuleBase
        {
            public NoPersistenceModule()
                : base("no-persistence", [typeof(NoPersistenceModule).Assembly])
            {
            }
        }
    }
}
