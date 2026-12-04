using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Modules;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Checks at module startup that <typeparamref name="TContext"/> can be created and maps the
    /// table a SQL Server messaging component needs - instead of failing on its first message.
    /// Building the model needs no database connection.
    /// </summary>
    /// <typeparam name="TContext">The module's EF Core context.</typeparam>
    /// <typeparam name="TRecord">The entity the component stores (<see cref="OutboxRecord"/> or <see cref="PoisonRecord"/>).</typeparam>
    internal sealed class TableMappingCheck<TContext, TRecord> : IModuleStartupCheck
        where TContext : DbContext
    {
        private readonly string component;
        private readonly string mappingCall;

        public TableMappingCheck(string component, string mappingCall)
        {
            this.component = component;
            this.mappingCall = mappingCall;
        }

        public void Check(IServiceProvider moduleServices)
        {
            using var scope = moduleServices.CreateScope();
            var factory = scope.ServiceProvider.GetService<IDbContextFactory<TContext>>()
                ?? throw new InvalidOperationException(
                    $"The SQL Server {component} needs an IDbContextFactory<{typeof(TContext).Name}> in the module: register its persistence first (e.g. WithSqlServer<TModule, {typeof(TContext).Name}>()).");

            using var context = factory.CreateDbContext();
            if (context.Model.FindEntityType(typeof(TRecord)) is null)
            {
                throw new InvalidOperationException(
                    $"The SQL Server {component} table is not mapped in {typeof(TContext).Name}: call modelBuilder.{mappingCall}() in its OnModelCreating, then add a migration.");
            }
        }
    }
}
