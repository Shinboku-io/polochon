using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Polochon.Abstractions.Modules;
using Polochon.Modules;

namespace Polochon.Persistence.SqlServer
{
    /// <summary>
    /// Lets a module swap its default EF Core provider for SQL Server. Module-level only - there is
    /// no host-level persistence registration to swap: only modules own <see cref="DbContext"/>s. A
    /// database is infrastructure: give it on the module's declaration (<c>p.Declare</c>), or on its
    /// host builder (<c>p.Host</c>) for a local module.
    /// </summary>
    /// <remarks>
    /// The context's default schema becomes the module's name in snake_case (<c>OrderHistory</c> →
    /// <c>order_history</c>), unless its <c>OnModelCreating</c> sets one with <c>HasDefaultSchema</c>: see
    /// <see cref="DbContextOptionsBuilderExtensions.UsePolochonModule(DbContextOptionsBuilder, string)"/>, to
    /// call in the context's design-time factory too. When the module starts, it fails if the context's
    /// migrations put a table in another schema than its model does.
    /// </remarks>
    public static class ServiceRegister
    {
        // A dedicated internal service provider for the SQL Server provider's own EF Core
        // machinery, built once and shared by every WithSqlServer() call in this process - the
        // EF Core-recommended way to use a provider without registering its internal services
        // into the ambient application container. Without this, a module's own default (e.g.
        // UseInMemoryDatabase, registered into that same ambient container) and this override
        // would both leave their provider's services behind in it, and EF Core refuses to pick
        // between two registered providers ("Only a single database provider can be registered
        // in a service provider").
        // It also gives each module's context its default schema (ModuleSchemaServices): options
        // extensions cannot add services to an internal service provider they are not building.
        private static readonly IServiceProvider SqlServerInternalServices = CreateInternalServices();

        /// <summary>
        /// Swaps <typeparamref name="TContext"/>'s default EF Core provider for SQL Server on a
        /// declared module, using a fixed connection string. Its callback runs after the module's own
        /// <c>ConfigureAdditionalServices</c> default, so it always wins.
        /// </summary>
        /// <typeparam name="TContext">The EF Core context type to reconfigure.</typeparam>
        /// <param name="builder">The module's declaration.</param>
        /// <param name="connectionString">The SQL Server connection string.</param>
        /// <param name="configureSqlServer">Optional SQL Server-specific options (retry policy, migrations assembly, ...).</param>
        /// <returns>The same builder, for chaining.</returns>
        public static IDurableModuleDeclaration WithSqlServer<TContext>(
            this IDurableModuleDeclaration builder,
            string connectionString,
            Action<SqlServerDbContextOptionsBuilder>? configureSqlServer = null)
            where TContext : DbContext
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

            return builder.WithSqlServer<TContext>(_ => connectionString, configureSqlServer);
        }

        /// <summary>
        /// Swaps <typeparamref name="TContext"/>'s default EF Core provider for SQL Server on a
        /// declared module, resolving the connection string from the module's own service provider at
        /// options-build time (e.g. from configuration, or a per-tenant resolver). Safe to depend on
        /// scoped services inside <paramref name="connectionStringFactory"/> specifically because the
        /// registration this produces is always <see cref="ServiceLifetime.Scoped"/>, not the EF
        /// default (Singleton) - a Singleton factory's options callback would only ever see the root provider.
        /// </summary>
        /// <remarks>
        /// A declaration runs in facades too, where the module's own services are not registered:
        /// <paramref name="connectionStringFactory"/> must not depend on them.
        /// </remarks>
        /// <typeparam name="TContext">The EF Core context type to reconfigure.</typeparam>
        /// <param name="builder">The module's declaration.</param>
        /// <param name="connectionStringFactory">Resolves the connection string given the module's service provider.</param>
        /// <param name="configureSqlServer">Optional SQL Server-specific options (retry policy, migrations assembly, ...).</param>
        /// <returns>The same builder, for chaining.</returns>
        public static IDurableModuleDeclaration WithSqlServer<TContext>(
            this IDurableModuleDeclaration builder,
            Func<IServiceProvider, string> connectionStringFactory,
            Action<SqlServerDbContextOptionsBuilder>? configureSqlServer = null)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.ConfigureInfrastructure(SqlServerRegistration<TContext>(connectionStringFactory, configureSqlServer));
        }

        /// <summary>
        /// Swaps <typeparamref name="TContext"/>'s default EF Core provider for SQL Server on a local
        /// module, using a fixed connection string - see
        /// <see cref="WithSqlServer{TContext}(IDurableModuleDeclaration, string, Action{SqlServerDbContextOptionsBuilder}?)"/>.
        /// A declared module gets its database on its declaration instead.
        /// </summary>
        /// <typeparam name="TContext">The EF Core context type to reconfigure.</typeparam>
        /// <param name="builder">The local module's host builder.</param>
        /// <param name="connectionString">The SQL Server connection string.</param>
        /// <param name="configureSqlServer">Optional SQL Server-specific options (retry policy, migrations assembly, ...).</param>
        /// <returns>The same builder, for chaining.</returns>
        public static IHostedModuleBuilder WithSqlServer<TContext>(
            this IHostedModuleBuilder builder,
            string connectionString,
            Action<SqlServerDbContextOptionsBuilder>? configureSqlServer = null)
            where TContext : DbContext
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

            return builder.WithSqlServer<TContext>(_ => connectionString, configureSqlServer);
        }

        /// <summary>
        /// Swaps <typeparamref name="TContext"/>'s default EF Core provider for SQL Server on a local
        /// module, resolving the connection string from the module's own service provider - see
        /// <see cref="WithSqlServer{TContext}(IDurableModuleDeclaration, Func{IServiceProvider, string}, Action{SqlServerDbContextOptionsBuilder}?)"/>.
        /// A declared module gets its database on its declaration instead.
        /// </summary>
        /// <typeparam name="TContext">The EF Core context type to reconfigure.</typeparam>
        /// <param name="builder">The local module's host builder.</param>
        /// <param name="connectionStringFactory">Resolves the connection string given the module's service provider.</param>
        /// <param name="configureSqlServer">Optional SQL Server-specific options (retry policy, migrations assembly, ...).</param>
        /// <returns>The same builder, for chaining.</returns>
        public static IHostedModuleBuilder WithSqlServer<TContext>(
            this IHostedModuleBuilder builder,
            Func<IServiceProvider, string> connectionStringFactory,
            Action<SqlServerDbContextOptionsBuilder>? configureSqlServer = null)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.ConfigureModule(SqlServerRegistration<TContext>(connectionStringFactory, configureSqlServer));
        }

        private static Action<IServiceCollection, IModularModule, IServiceProvider> SqlServerRegistration<TContext>(
            Func<IServiceProvider, string> connectionStringFactory,
            Action<SqlServerDbContextOptionsBuilder>? configureSqlServer)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(connectionStringFactory);

            return (services, module, hostServices) =>
            {
                // AddDbContextFactory<TContext>() registers DbContextOptions<TContext>, the
                // non-generic DbContextOptions forwarder, IDbContextFactory<TContext>, and
                // TContext itself (as a scoped service) via TryAdd - so calling it again here,
                // after the module's own default (e.g. UseInMemoryDatabase) already ran, would
                // silently do nothing unless what's already there is removed first. RemoveAll on
                // the non-generic DbContextOptions assumes one DbContext type per module, true of
                // every module in this kernel today. Since EF Core 9, AddDbContextFactory also
                // registers each configuration callback as an IDbContextOptionsConfiguration<TContext>,
                // all of them applied in turn: left in place, the default's (e.g. UseInMemoryDatabase)
                // would still configure the context, and modules swapped to SQL Server in one
                // process would hand the shared internal services different options.
                services.RemoveAll<IDbContextOptionsConfiguration<TContext>>();
                services.RemoveAll<TContext>();
                services.RemoveAll<DbContextOptions<TContext>>();
                services.RemoveAll<DbContextOptions>();
                services.RemoveAll<IDbContextFactory<TContext>>();

                _ = services.AddDbContextFactory<TContext>(
                    (sp, optionsBuilder) => optionsBuilder
                        .UseInternalServiceProvider(SqlServerInternalServices)
                        .UseSqlServer(connectionStringFactory(sp), configureSqlServer)
                        .UsePolochonModule(module.Name),
                    ServiceLifetime.Scoped);

                services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleStartupCheck, ModuleSchemaCheck<TContext>>());
            };
        }

        private static ServiceProvider CreateInternalServices()
        {
            var services = new ServiceCollection().AddEntityFrameworkSqlServer();
            ModuleSchemaServices.Add(services);
            return services.BuildServiceProvider();
        }
    }
}
