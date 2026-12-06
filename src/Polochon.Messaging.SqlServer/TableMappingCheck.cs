using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polochon.Modules;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Checks at module startup that <typeparamref name="TContext"/> can be created and maps the
    /// table a SQL Server messaging component needs - instead of failing on its first message.
    /// Building the model needs no database connection. A context that cannot be created at startup
    /// (e.g. its connection string is resolved per request) is not checked.
    /// </summary>
    /// <typeparam name="TContext">The module's EF Core context.</typeparam>
    /// <typeparam name="TRecord">The entity the component stores (e.g. <see cref="OutboxRecord"/>).</typeparam>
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
            TContext? context;
            try
            {
                context = scope.ServiceProvider.GetService<IDbContextFactory<TContext>>()?.CreateDbContext();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // E.g. a per-tenant connection string, resolvable only within a request: nothing to check here.
                moduleServices.GetService<ILogger<TableMappingCheck<TContext, TRecord>>>()?.LogDebug(
                    ex, "Could not create {Context} at startup: the mapping of the SQL Server {Component} table is not checked", typeof(TContext).Name, component);
                return;
            }

            using var owned = context
                ?? throw new InvalidOperationException(
                    $"The SQL Server {component} needs an IDbContextFactory<{typeof(TContext).Name}> in the module: register its persistence first (e.g. WithSqlServer<TModule, {typeof(TContext).Name}>()).");

            if (owned.Model.FindEntityType(typeof(TRecord)) is null)
            {
                throw new InvalidOperationException(
                    $"The SQL Server {component} table is not mapped in {typeof(TContext).Name}: call modelBuilder.{mappingCall}() in its OnModelCreating, then add a migration.");
            }
        }
    }
}
