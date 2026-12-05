using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Modules;
using Polochon.Modules;
using Xunit;

namespace Polochon.Persistence.SqlServer.Tests
{
    /// <summary>
    /// Tests that <c>WithSqlServer</c> replaces a module's default provider entirely, leaving none of
    /// its configuration behind, so several modules swapped to SQL Server share EF Core's internal
    /// SQL Server services in one process.
    /// </summary>
    public sealed class DefaultProviderSwapTests
    {
        private const string ConnectionString = "Server=(local);Database=Fake;TrustServerCertificate=True;";

        /// <summary>The swapped context carries SQL Server's options only, none of the default in-memory provider.</summary>
        [Fact(DisplayName = "WithSqlServer leaves nothing of the module's default provider")]
        public async Task WithSqlServerLeavesNothingOfTheDefaultProvider()
        {
            await using var provider = await StartAsync(p => p.Host<FakeModule>(h => h.WithSqlServer<FakeDbContext>(ConnectionString)));
            await using var context = await CreateContextAsync<FakeModule, FakeDbContext>(provider);

            var extensions = context.GetService<IDbContextOptions>().Extensions.Select(extension => extension.GetType().Name).ToList();

            Assert.DoesNotContain(extensions, name => name.Contains("InMemory", StringComparison.Ordinal));
        }

        /// <summary>
        /// Two modules swapped to SQL Server, one with a default in-memory provider and one without,
        /// both build their model: EF Core's shared internal services see the same options from both.
        /// </summary>
        [Fact(DisplayName = "Two modules swapped to SQL Server in one process both work")]
        public async Task TwoModulesSwappedToSqlServerBothWork()
        {
            await using var provider = await StartAsync(p => p
                .Host<FakeModule>(h => h.WithSqlServer<FakeDbContext>(ConnectionString))
                .Host<BareModule>(h => h.WithSqlServer<BareDbContext>(ConnectionString)));

            await using var fake = await CreateContextAsync<FakeModule, FakeDbContext>(provider);
            await using var bare = await CreateContextAsync<BareModule, BareDbContext>(provider);

            Assert.NotNull(fake.Model);
            Assert.NotNull(bare.Model);
        }

        private static async Task<ServiceProvider> StartAsync(Action<PolochonBuilder> configure)
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(configure);
            var provider = services.BuildServiceProvider();
            foreach (var module in provider.GetServices<IModularModule>())
            {
                await module.InitializeAsync();
            }

            return provider;
        }

        private static async Task<TContext> CreateContextAsync<TModule, TContext>(IServiceProvider provider)
            where TModule : ModuleBase
            where TContext : DbContext
        {
            var module = provider.GetServices<IModularModule>().OfType<TModule>().Single();
            return await module.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContextAsync();
        }

        /// <summary>A module registering no default provider: its context is given by <c>WithSqlServer</c> alone.</summary>
        [SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Created by AddPolochon, through dependency injection.")]
        private sealed class BareModule : ModuleBase
        {
            public BareModule()
                : base("bare", [])
            {
            }
        }

        /// <summary>The context of <see cref="BareModule"/>.</summary>
        private sealed class BareDbContext(DbContextOptions<BareDbContext> options) : DbContext(options);
    }
}
