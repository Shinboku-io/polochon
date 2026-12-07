using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polochon.Modules;

namespace Polochon.Persistence.SqlServer
{
    /// <summary>
    /// Fails the module's startup when its context's migrations put a table in another schema than the
    /// module's model does: typically migrations created without <c>UsePolochonModule</c> in the design-time
    /// factory, or created before 0.10, when a context without <c>HasDefaultSchema</c> used <c>dbo</c>.
    /// Without it, the application would query tables its migrations never created.
    /// </summary>
    /// <typeparam name="TContext">The module's context.</typeparam>
    internal sealed class ModuleSchemaCheck<TContext> : IModuleStartupCheck
        where TContext : DbContext
    {
        private const string SqlServerDefaultSchema = "dbo";

        /// <inheritdoc/>
        public void Check(IServiceProvider moduleServices)
        {
            using var scope = moduleServices.CreateScope();
            TContext context;
            try
            {
                context = scope.ServiceProvider.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContext();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // E.g. a per-tenant connection string, resolvable only within a request: nothing to compare here.
                moduleServices.GetService<ILogger<ModuleSchemaCheck<TContext>>>()?.LogDebug(
                    ex, "Could not create {Context} at startup: its migrations' schema is not checked", typeof(TContext).Name);
                return;
            }

            using (context)
            {
                Compare(context);
            }
        }

        private static void Compare(TContext context)
        {
            var module = ModuleSchemaServices.Module(context.GetService<IDbContextOptions>());
            var snapshot = context.GetService<IMigrationsAssembly>().ModelSnapshot?.Model;
            if (module is null || snapshot is null)
            {
                return;
            }

            var model = context.GetService<IDesignTimeModel>().Model;
            foreach (var entity in model.GetEntityTypes())
            {
                var migrated = snapshot.FindEntityType(entity.Name);
                var table = entity.GetTableName();
                if (migrated?.GetTableName() is null || table is null)
                {
                    continue;
                }

                var schema = entity.GetSchema() ?? SqlServerDefaultSchema;
                var migratedSchema = migrated.GetSchema() ?? SqlServerDefaultSchema;
                if (!string.Equals(schema, migratedSchema, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"the migrations of {typeof(TContext).Name} put table '{table}' in schema '{migratedSchema}', but the module's model puts it in '{schema}' (the module's default schema is '{module.Schema}'). " +
                        $"Either add UsePolochonModule(\"{module.ModuleName}\") to the context's design-time factory and add a migration, or keep the migrated schema with HasDefaultSchema(\"{migratedSchema}\") in OnModelCreating.");
                }
            }
        }
    }
}
