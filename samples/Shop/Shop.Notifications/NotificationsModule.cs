using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Modules;
using Shop.Notifications.Application;
using Shop.Notifications.Infrastructure;

namespace Shop.Notifications
{
    /// <summary>
    /// The notifications module: confirms each order the orders module places. Its Host maps the
    /// <c>OrderPlaced</c> event to a <see cref="SendOrderConfirmation"/> worker message; its Worker sends
    /// the confirmation.
    /// </summary>
    /// <remarks>
    /// It cannot run as a local module (hosted, not declared), as in the monolith: a module with worker
    /// message handlers needs a declared worker inbox, so a Worker process can read it.
    /// </remarks>
    internal sealed class NotificationsModule : ModuleBase
    {
        public const string ModuleName = "notifications";

        public NotificationsModule()
            : base(ModuleName, [typeof(NotificationsModule).Assembly])
        {
        }

        protected override void ConfigureAdditionalServices(IServiceCollection services)
        {
            // The context comes from the declaration's WithSqlServer: this module is always declared.
            _ = services.AddScoped<NotificationsUnitOfWork>();
        }

        protected override void ConfigureWorkerServices(IServiceCollection services)
        {
            // Only where the module runs as a Worker: a Host never holds the sender (in an application,
            // a client holding a secret, e.g. a mail service's API key), and its container validates without it.
            _ = services.AddSingleton<IOrderConfirmationSender, ConsoleOrderConfirmationSender>();
        }

        protected override async Task OnInitializedAsync()
        {
            // Samples only: creates the database, and the module's schema, on first run. An application
            // applies migrations.
            await using var scope = ServiceProvider.CreateAsyncScope();
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<NotificationsDbContext>>().CreateDbContextAsync();
            _ = await context.Database.EnsureCreatedAsync();
        }
    }
}
