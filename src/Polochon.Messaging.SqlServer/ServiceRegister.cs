using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Modules;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Lets a module swap its default in-memory <see cref="IOutbox"/> (see <c>MemoryOutbox</c>), and
    /// the outbox error queue that comes with it, for durable ones stored in its own SQL Server
    /// database. They are the module's infrastructure: give them on its declaration
    /// (<c>p.Declare</c>), or on its host builder (<c>p.Host</c>) for a local module.
    /// </summary>
    public static class ServiceRegister
    {
        /// <summary>
        /// Swaps a declared module's default in-memory <see cref="IOutbox"/> and its error queue for a
        /// <see cref="SqlServerOutbox{TContext}"/> and its <see cref="SqlServerOutboxErrorQueue{TContext}"/>,
        /// both stored in <typeparamref name="TContext"/>'s database. Its callback runs after the
        /// module's own default registration, so it always wins.
        /// </summary>
        /// <remarks>
        /// <typeparamref name="TContext"/> must map the outbox and its error queue tables: call
        /// <see cref="ModelBuilderExtensions.AddPolochonOutbox"/> in its <c>OnModelCreating</c> and add
        /// a migration. The module's <c>UnitOfWork&lt;TContext&gt;</c> then saves integration events
        /// in the same transaction as its changes, and the event bus relays them at least once. The
        /// mapping is checked when the module initializes: a missing one fails the host's startup.
        /// </remarks>
        /// <typeparam name="TContext">The module's EF Core context, which maps the outbox table.</typeparam>
        /// <param name="builder">The module's declaration.</param>
        /// <param name="options">Leases, retention, delays and read frequency, or <c>null</c> for the defaults.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="SqlServerOutboxOptions"/>.</exception>
        public static IDurableModuleDeclaration WithSqlServerOutbox<TContext>(
            this IDurableModuleDeclaration builder,
            SqlServerOutboxOptions? options = null)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.ConfigureInfrastructure(SqlServerOutboxRegistration<TContext>(options));
        }

        /// <summary>
        /// Swaps a local module's default in-memory <see cref="IOutbox"/> and its error queue for a
        /// <see cref="SqlServerOutbox{TContext}"/> and its <see cref="SqlServerOutboxErrorQueue{TContext}"/> -
        /// see <see cref="WithSqlServerOutbox{TContext}(IDurableModuleDeclaration, SqlServerOutboxOptions?)"/>.
        /// A declared module gets it on its declaration instead.
        /// </summary>
        /// <typeparam name="TContext">The module's EF Core context, which maps the outbox table.</typeparam>
        /// <param name="builder">The local module's host builder.</param>
        /// <param name="options">Leases, retention, delays and read frequency, or <c>null</c> for the defaults.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="SqlServerOutboxOptions"/>.</exception>
        public static IHostedModuleBuilder WithSqlServerOutbox<TContext>(
            this IHostedModuleBuilder builder,
            SqlServerOutboxOptions? options = null)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.ConfigureModule(SqlServerOutboxRegistration<TContext>(options));
        }

        private static Action<IServiceCollection, IModularModule, IServiceProvider> SqlServerOutboxRegistration<TContext>(SqlServerOutboxOptions? options)
            where TContext : DbContext
        {
            var effectiveOptions = options ?? new SqlServerOutboxOptions();

            // Fail at registration, not when the module first resolves its outbox.
            effectiveOptions.Validate();

            return (services, _, _) =>
            {
                services.RemoveAll<IOutbox>();
                services.RemoveAll<IOutboxWriter>();
                services.RemoveAll<IOutboxReader>();

                _ = services.AddSingleton(sp => new SqlServerOutbox<TContext>(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    effectiveOptions,
                    sp.GetRequiredService<ILogger<SqlServerOutbox<TContext>>>(),
                    sp.GetService<TimeProvider>()));
                _ = services.AddSingleton<IOutbox>(sp => sp.GetRequiredService<SqlServerOutbox<TContext>>());
                _ = services.AddSingleton<IOutboxWriter>(sp => sp.GetRequiredService<SqlServerOutbox<TContext>>());
                _ = services.AddSingleton<IOutboxReader>(sp => sp.GetRequiredService<SqlServerOutbox<TContext>>());
                _ = services.AddSingleton<IModuleStartupCheck>(new TableMappingCheck<TContext, OutboxRecord>("outbox", nameof(ModelBuilderExtensions.AddPolochonOutbox)));
                _ = services.AddSingleton<IModuleStartupCheck>(new TableMappingCheck<TContext, OutboxErrorRecord>("outbox error queue", nameof(ModelBuilderExtensions.AddPolochonOutbox)));
            };
        }
    }
}
