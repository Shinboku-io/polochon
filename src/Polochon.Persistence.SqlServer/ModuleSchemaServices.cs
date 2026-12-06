using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Polochon.Persistence.SqlServer
{
    /// <summary>
    /// The EF Core internal services that give a module's context its default schema: a convention that
    /// sets it, and a model cache key per module, so two modules sharing a context type get a model each.
    /// </summary>
    internal static class ModuleSchemaServices
    {
        /// <summary>Adds the services to EF Core's internal services.</summary>
        /// <param name="services">EF Core's internal service collection.</param>
        public static void Add(IServiceCollection services)
        {
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IConventionSetPlugin, ModuleSchemaConventionPlugin>());
            _ = services.Replace(ServiceDescriptor.Singleton<IModelCacheKeyFactory, ModuleModelCacheKeyFactory>());
        }

        /// <summary>The module a context's options name, if any.</summary>
        /// <param name="options">The context's options.</param>
        /// <returns>The module's extension, or <c>null</c>.</returns>
        public static PolochonModuleOptionsExtension? Module(IDbContextOptions options) => options.FindExtension<PolochonModuleOptionsExtension>();

        private sealed class ModuleSchemaConventionPlugin(IDbContextOptions options) : IConventionSetPlugin
        {
            public ConventionSet ModifyConventions(ConventionSet conventionSet)
            {
                if (Module(options) is { } module)
                {
                    conventionSet.Add(new ModuleSchemaConvention(module.Schema));
                }

                return conventionSet;
            }
        }

        // Set by convention: an explicit HasDefaultSchema in OnModelCreating overrides it.
        private sealed class ModuleSchemaConvention(string schema) : IModelInitializedConvention
        {
            public void ProcessModelInitialized(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
                => _ = modelBuilder.HasDefaultSchema(schema);
        }

        private sealed class ModuleModelCacheKeyFactory : IModelCacheKeyFactory
        {
            public object Create(DbContext context, bool designTime)
                => (context.GetType(), Module(context.GetService<IDbContextOptions>())?.ModuleName, designTime);
        }
    }
}
