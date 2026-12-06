using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Modules;

namespace Polochon.Persistence.SqlServer
{
    /// <summary>
    /// Tells EF Core which module a context belongs to (<see cref="DbContextOptionsBuilderExtensions.UsePolochonModule(Microsoft.EntityFrameworkCore.DbContextOptionsBuilder, string)"/>),
    /// so its model's default schema is the module's name in snake_case.
    /// </summary>
    internal sealed class PolochonModuleOptionsExtension : IDbContextOptionsExtension
    {
        private ExtensionInfo? info;

        /// <summary>Initializes a new instance of the <see cref="PolochonModuleOptionsExtension"/> class.</summary>
        /// <param name="moduleName">The module's name.</param>
        /// <exception cref="ArgumentException">The name has nothing to derive a schema from.</exception>
        public PolochonModuleOptionsExtension(string moduleName)
        {
            ModuleName = moduleName;
            Schema = ModuleNames.ToSnakeCase(moduleName);
        }

        /// <summary>Gets the module's name.</summary>
        public string ModuleName { get; }

        /// <summary>Gets the module's default schema: its name in snake_case.</summary>
        public string Schema { get; }

        /// <inheritdoc/>
        public DbContextOptionsExtensionInfo Info => info ??= new ExtensionInfo(this);

        /// <inheritdoc/>
        /// <remarks>
        /// Applied when EF Core builds the context's internal services itself (e.g. design-time tools
        /// with <c>UsePolochonModule</c>). <c>WithSqlServer</c>'s shared internal services have them already.
        /// </remarks>
        public void ApplyServices(IServiceCollection services) => ModuleSchemaServices.Add(services);

        /// <inheritdoc/>
        public void Validate(IDbContextOptions options)
        {
            // Nothing to validate: the module's name was checked when the extension was created.
        }

        private sealed class ExtensionInfo(PolochonModuleOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
        {
            private new PolochonModuleOptionsExtension Extension => (PolochonModuleOptionsExtension)base.Extension;

            public override bool IsDatabaseProvider => false;

            public override string LogFragment => $"PolochonModule={Extension.ModuleName} ";

            public override int GetServiceProviderHashCode() => StringComparer.Ordinal.GetHashCode(Extension.ModuleName);

            public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other)
                => other is ExtensionInfo module && string.Equals(module.Extension.ModuleName, Extension.ModuleName, StringComparison.Ordinal);

            public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
                => debugInfo["Polochon:Module"] = Extension.ModuleName;
        }
    }
}
