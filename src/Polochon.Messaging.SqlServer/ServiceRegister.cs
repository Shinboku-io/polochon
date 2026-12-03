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
    /// Lets a module swap its default in-memory <see cref="IOutbox"/> (see <c>MemoryOutbox</c>) for
    /// a durable, transactional one stored in its own SQL Server database. Module-level only, like
    /// <c>WithSqlServer()</c> and <c>WithAzureQueueInbox()</c>: the outbox is registered per module.
    /// </summary>
    public static class ServiceRegister
    {
        /// <summary>
        /// Swaps this module's default in-memory <see cref="IOutbox"/> for a
        /// <see cref="SqlServerOutbox{TContext}"/> stored in <typeparamref name="TContext"/>'s
        /// database. Queues a callback (via <see cref="IModularModuleBuilder{TModule}.ConfigureModule"/>)
        /// that runs after the module's own default registration, so it always wins.
        /// </summary>
        /// <remarks>
        /// <typeparamref name="TContext"/> must map the outbox table: call
        /// <see cref="ModelBuilderExtensions.AddPolochonOutbox"/> in its <c>OnModelCreating</c> and add
        /// a migration. The module's <c>UnitOfWork&lt;TContext&gt;</c> then saves integration events
        /// in the same transaction as its changes, and the event bus relays them at least once. The
        /// mapping is checked when the module initializes: a missing one fails the host's startup.
        /// </remarks>
        /// <typeparam name="TModule">The module type this builder was created for.</typeparam>
        /// <typeparam name="TContext">The module's EF Core context, which maps the outbox table.</typeparam>
        /// <param name="builder">The module builder to configure.</param>
        /// <param name="options">Leases, retention, delays and read frequency, or <c>null</c> for the defaults.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="SqlServerOutboxOptions"/>.</exception>
        public static IModularModuleBuilder<TModule> WithSqlServerOutbox<TModule, TContext>(
            this IModularModuleBuilder<TModule> builder,
            SqlServerOutboxOptions? options = null)
            where TModule : IModularModule
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            var effectiveOptions = options ?? new SqlServerOutboxOptions();

            // Fail at registration, not when the module first resolves its outbox.
            effectiveOptions.Validate();

            return builder.ConfigureModule((services, _, _) =>
            {
                services.RemoveAll<IOutbox>();
                services.RemoveAll<IOutboxWriter>();
                services.RemoveAll<IOutboxReader>();

                services.AddSingleton(sp => new SqlServerOutbox<TContext>(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    effectiveOptions,
                    sp.GetRequiredService<IErrorQueue>(),
                    sp.GetRequiredService<ILogger<SqlServerOutbox<TContext>>>(),
                    sp.GetService<TimeProvider>()));
                services.AddSingleton<IOutbox>(sp => sp.GetRequiredService<SqlServerOutbox<TContext>>());
                services.AddSingleton<IOutboxWriter>(sp => sp.GetRequiredService<SqlServerOutbox<TContext>>());
                services.AddSingleton<IOutboxReader>(sp => sp.GetRequiredService<SqlServerOutbox<TContext>>());
                services.AddSingleton<IModuleStartupCheck>(new TableMappingCheck<TContext, OutboxRecord>("outbox", nameof(ModelBuilderExtensions.AddPolochonOutbox)));
            });
        }

        /// <summary>
        /// Swaps this module's error queue for a <see cref="SqlServerErrorQueue{TContext}"/> stored
        /// in <typeparamref name="TContext"/>'s database, so invalid and abandoned messages survive a
        /// restart and can be inspected and deleted through <see cref="IErrorQueueMonitor"/>.
        /// </summary>
        /// <remarks>
        /// <typeparamref name="TContext"/> must map the error queue table: call
        /// <see cref="ModelBuilderExtensions.AddPolochonErrorQueue"/> in its <c>OnModelCreating</c>
        /// and add a migration; the mapping is checked when the module initializes. Call it after any
        /// other registration replacing the error queue (e.g.
        /// <c>WithAzureQueueInbox</c>, whose inbox also serves as error queue): the last one wins.
        /// </remarks>
        /// <typeparam name="TModule">The module type this builder was created for.</typeparam>
        /// <typeparam name="TContext">The module's EF Core context, which maps the error queue table.</typeparam>
        /// <param name="builder">The module builder to configure.</param>
        /// <param name="serializerOptions">How integration events are serialized into the table, or <c>null</c> for <see cref="System.Text.Json.JsonSerializerDefaults.General"/>.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IModularModuleBuilder<TModule> WithSqlServerErrorQueue<TModule, TContext>(
            this IModularModuleBuilder<TModule> builder,
            System.Text.Json.JsonSerializerOptions? serializerOptions = null)
            where TModule : IModularModule
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.ConfigureModule((services, _, _) =>
            {
                services.RemoveAll<IErrorQueue>();

                services.AddSingleton(sp => new SqlServerErrorQueue<TContext>(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<ILogger<SqlServerErrorQueue<TContext>>>(),
                    serializerOptions));
                services.AddSingleton<IErrorQueue>(sp => sp.GetRequiredService<SqlServerErrorQueue<TContext>>());
                services.AddSingleton<IModuleStartupCheck>(new TableMappingCheck<TContext, ErrorRecord>("error queue", nameof(ModelBuilderExtensions.AddPolochonErrorQueue)));
            });
        }
    }
}
