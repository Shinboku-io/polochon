using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Modules;
using Shop.Orders.Infrastructure;

namespace Shop.Orders
{
    /// <summary>The orders module: learns the catalog's items from its <c>ItemRegistered</c> events, takes orders for them and publishes <c>OrderPlaced</c>.</summary>
    internal sealed class OrdersModule : ModuleBase
    {
        public const string ModuleName = "orders";

        public OrdersModule()
            : base(ModuleName, [typeof(OrdersModule).Assembly])
        {
        }

        protected override void ConfigureAdditionalServices(IServiceCollection services)
        {
            // In memory by default (the monolith). A declaration's WithSqlServer, which runs after
            // this, swaps in SQL Server.
            _ = services.AddDbContextFactory<OrdersDbContext>(options => options.UseInMemoryDatabase(ModuleName), ServiceLifetime.Scoped);
            _ = services.AddScoped<OrdersUnitOfWork>();

            // Query handlers read through the context the scope's unit of work owns.
            _ = services.AddScoped(sp => sp.GetRequiredService<OrdersUnitOfWork>().Context);
        }

        protected override async Task OnInitializedAsync()
        {
            // Samples only: creates the database on first run. An application applies migrations.
            await using var scope = ServiceProvider.CreateAsyncScope();
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<OrdersDbContext>>().CreateDbContextAsync();
            _ = await context.Database.EnsureCreatedAsync();
        }
    }
}
