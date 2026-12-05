using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Modules;
using Shop.Catalog.Infrastructure;

namespace Shop.Catalog
{
    /// <summary>The catalog module: registers items and publishes <c>ItemRegistered</c>.</summary>
    internal sealed class CatalogModule : ModuleBase
    {
        public const string ModuleName = "catalog";

        public CatalogModule()
            : base(ModuleName, [typeof(CatalogModule).Assembly])
        {
        }

        protected override void ConfigureAdditionalServices(IServiceCollection services)
        {
            // In memory by default (the monolith). A declaration's WithSqlServer, which runs after
            // this, swaps in SQL Server.
            _ = services.AddDbContextFactory<CatalogDbContext>(options => options.UseInMemoryDatabase(ModuleName), ServiceLifetime.Scoped);
            _ = services.AddScoped<CatalogUnitOfWork>();

            // Query handlers read through the context the scope's unit of work owns.
            _ = services.AddScoped(sp => sp.GetRequiredService<CatalogUnitOfWork>().Context);
        }

        protected override async Task OnInitializedAsync()
        {
            // Samples only: creates the database on first run. An application applies migrations.
            await using var scope = ServiceProvider.CreateAsyncScope();
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<CatalogDbContext>>().CreateDbContextAsync();
            _ = await context.Database.EnsureCreatedAsync();
        }
    }
}
