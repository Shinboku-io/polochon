using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Modules;
using Polochon.Modules;
using Xunit;

namespace Polochon.Persistence.SqlServer.Tests
{
    /// <summary>
    /// Tests for the module's default schema: <c>WithSqlServer</c> (and <c>UsePolochonModule</c>) makes a
    /// context's default schema the module's name in snake_case, unless the context sets one, and the
    /// module fails to start when its migrations put a table elsewhere.
    /// </summary>
    public sealed class ModuleSchemaTests
    {
        private const string ConnectionString = "Server=(local);Database=Fake;TrustServerCertificate=True;";

        /// <summary>A context without a default schema gets the module's name in snake_case.</summary>
        [Fact(DisplayName = "The default schema is the module's name in snake_case")]
        public async Task DefaultSchemaIsTheModuleNameInSnakeCase()
        {
            await using var provider = await StartAsync(p => p.Host<OrderHistoryModule>(h => h.WithSqlServer<WidgetDbContext>(ConnectionString)));
            await using var context = await CreateContextAsync<OrderHistoryModule, WidgetDbContext>(provider);

            Assert.Equal("order_history", context.Model.GetDefaultSchema());
            Assert.Equal("order_history", context.Model.FindEntityType(typeof(Widget))!.GetSchema());
        }

        /// <summary>A schema set in <c>OnModelCreating</c> wins over the module's.</summary>
        [Fact(DisplayName = "HasDefaultSchema in OnModelCreating wins over the module's schema")]
        public async Task ExplicitDefaultSchemaWins()
        {
            await using var provider = await StartAsync(p => p.Host<OrderHistoryModule>(h => h.WithSqlServer<KeptDbContext>(ConnectionString)));
            await using var context = await CreateContextAsync<OrderHistoryModule, KeptDbContext>(provider);

            Assert.Equal("dbo", context.Model.GetDefaultSchema());
        }

        /// <summary>Two modules sharing a context type each get their own model, in their own schema.</summary>
        [Fact(DisplayName = "Two modules sharing a context type each get their own schema")]
        public async Task ModulesSharingAContextTypeGetTheirOwnSchema()
        {
            await using var provider = await StartAsync(p => p
                .Host<OrderHistoryModule>(h => h.WithSqlServer<WidgetDbContext>(ConnectionString))
                .Host<CatalogModule>(h => h.WithSqlServer<WidgetDbContext>(ConnectionString)));
            await using var history = await CreateContextAsync<OrderHistoryModule, WidgetDbContext>(provider);
            await using var catalog = await CreateContextAsync<CatalogModule, WidgetDbContext>(provider);

            Assert.Equal("order_history", history.Model.GetDefaultSchema());
            Assert.Equal("catalog", catalog.Model.GetDefaultSchema());
        }

        /// <summary>
        /// <c>UsePolochonModule</c> on options EF Core builds its own internal services for (as a design-time
        /// factory does) gives the same schema.
        /// </summary>
        [Fact(DisplayName = "UsePolochonModule gives a design-time context the module's schema")]
        public async Task UsePolochonModuleGivesDesignTimeContextTheSchema()
        {
            var options = new DbContextOptionsBuilder<WidgetDbContext>()
                .UseSqlServer(ConnectionString)
                .UsePolochonModule("OrderHistory")
                .Options;
            await using var context = new WidgetDbContext(options);

            Assert.Equal("order_history", context.Model.GetDefaultSchema());
        }

        /// <summary>
        /// EF Core's migrations history table keeps EF Core's own default (no schema), whether the context
        /// relies on the module's schema or keeps another one explicitly: otherwise, a context keeping
        /// <c>dbo</c> would look for its applied migrations in the module's schema, and rerun them all.
        /// </summary>
        [Fact(DisplayName = "The migrations history table does not follow the module's schema")]
        public async Task HistoryTableDoesNotFollowTheModuleSchema()
        {
            await using var byModule = new WidgetDbContext(new DbContextOptionsBuilder<WidgetDbContext>()
                .UseSqlServer(ConnectionString).UsePolochonModule("OrderHistory").Options);
            await using var keptDbo = new KeptDbContext(new DbContextOptionsBuilder<KeptDbContext>()
                .UseSqlServer(ConnectionString).UsePolochonModule("OrderHistory").Options);

            Assert.Contains("CREATE TABLE [__EFMigrationsHistory]", HistoryScript(byModule), StringComparison.Ordinal);
            Assert.Contains("CREATE TABLE [__EFMigrationsHistory]", HistoryScript(keptDbo), StringComparison.Ordinal);
            Assert.Equal("order_history", byModule.Model.GetDefaultSchema());
        }

        /// <summary><c>MigrationsHistoryTable</c> still places the history table where it says.</summary>
        [Fact(DisplayName = "MigrationsHistoryTable still names the history table's schema")]
        public async Task MigrationsHistoryTableStillNamesTheSchema()
        {
            await using var context = new WidgetDbContext(new DbContextOptionsBuilder<WidgetDbContext>()
                .UseSqlServer(ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "order_history"))
                .UsePolochonModule("OrderHistory").Options);

            Assert.Contains("CREATE TABLE [order_history].[__EFMigrationsHistory]", HistoryScript(context), StringComparison.Ordinal);
        }

        /// <summary>A context without <c>UsePolochonModule</c> keeps EF Core's default: no schema.</summary>
        [Fact(DisplayName = "A context without UsePolochonModule has no default schema")]
        public async Task ContextWithoutModuleHasNoDefaultSchema()
        {
            var options = new DbContextOptionsBuilder<WidgetDbContext>().UseSqlServer(ConnectionString).Options;
            await using var context = new WidgetDbContext(options);

            Assert.Null(context.Model.GetDefaultSchema());
        }

        /// <summary><c>UsePolochonModule</c> refuses a name it cannot derive a schema from.</summary>
        [Fact(DisplayName = "UsePolochonModule refuses a name without letters or digits")]
        public void UsePolochonModuleRefusesInvalidNames()
        {
            _ = Assert.ThrowsAny<ArgumentException>(() => new DbContextOptionsBuilder<WidgetDbContext>().UsePolochonModule("--"));
            _ = Assert.Throws<ArgumentNullException>(() => DbContextOptionsBuilderExtensions.UsePolochonModule(null!, "Orders"));
        }

        /// <summary>
        /// Migrations that put a table in <c>dbo</c> (made before 0.10, or without <c>UsePolochonModule</c>)
        /// fail the module's startup, saying both ways out.
        /// </summary>
        [Fact(DisplayName = "Migrations in another schema than the model fail the module's startup")]
        public async Task MigrationsInAnotherSchemaFailAtStartup()
        {
            await using var provider = Build(p => p.Host<OrderHistoryModule>(h => h.WithSqlServer<LegacyDbContext>(ConnectionString)));
            var module = provider.GetServices<IModularModule>().Single();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => module.InitializeAsync());

            Assert.Contains("Module 'OrderHistory' is misconfigured", exception.Message, StringComparison.Ordinal);
            Assert.Contains("put table 'Widgets' in schema 'dbo', but the module's model puts it in 'order_history'", exception.Message, StringComparison.Ordinal);
            Assert.Contains("UsePolochonModule(\"OrderHistory\")", exception.Message, StringComparison.Ordinal);
            Assert.Contains("HasDefaultSchema(\"dbo\")", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>Migrations matching the model start: kept in <c>dbo</c> explicitly, or made in the module's schema.</summary>
        [Fact(DisplayName = "Migrations in the model's schema start")]
        public async Task MigrationsInTheModelSchemaStart()
        {
            await using var provider = await StartAsync(p => p
                .Host<OrderHistoryModule>(h => h.WithSqlServer<KeptDbContext>(ConnectionString))
                .Host<CatalogModule>(h => h.WithSqlServer<CurrentDbContext>(ConnectionString)));

            Assert.All(provider.GetServices<IModularModule>(), module => Assert.NotNull(((ModuleBase)module).ServiceProvider));
        }

        private static string HistoryScript(DbContext context)
            => context.GetService<IHistoryRepository>().GetCreateScript();

        private static ServiceProvider Build(Action<PolochonBuilder> configure)
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(configure);
            return services.BuildServiceProvider();
        }

        private static async Task<ServiceProvider> StartAsync(Action<PolochonBuilder> configure)
        {
            var provider = Build(configure);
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

        [SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Created by AddPolochon, through dependency injection.")]
        private sealed class OrderHistoryModule : ModuleBase
        {
            public OrderHistoryModule()
                : base("OrderHistory", [])
            {
            }
        }

        [SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Created by AddPolochon, through dependency injection.")]
        private sealed class CatalogModule : ModuleBase
        {
            public CatalogModule()
                : base("Catalog", [])
            {
            }
        }
    }
}
