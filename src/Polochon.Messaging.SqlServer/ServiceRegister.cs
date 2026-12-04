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
        /// Swaps this module's default in-memory <see cref="IOutbox"/> and its error queue for a
        /// <see cref="SqlServerOutbox{TContext}"/> and its <see cref="SqlServerOutboxErrorQueue{TContext}"/>,
        /// both stored in <typeparamref name="TContext"/>'s database. Queues a callback (via <see cref="IModularModuleBuilder{TModule}.ConfigureModule"/>)
        /// that runs after the module's own default registration, so it always wins.
        /// </summary>
        /// <remarks>
        /// <typeparamref name="TContext"/> must map the outbox and its error queue tables: call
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
                    sp.GetRequiredService<ILogger<SqlServerOutbox<TContext>>>(),
                    sp.GetService<TimeProvider>()));
                services.AddSingleton<IOutbox>(sp => sp.GetRequiredService<SqlServerOutbox<TContext>>());
                services.AddSingleton<IOutboxWriter>(sp => sp.GetRequiredService<SqlServerOutbox<TContext>>());
                services.AddSingleton<IOutboxReader>(sp => sp.GetRequiredService<SqlServerOutbox<TContext>>());
                services.AddSingleton<IModuleStartupCheck>(new TableMappingCheck<TContext, OutboxRecord>("outbox", nameof(ModelBuilderExtensions.AddPolochonOutbox)));
                services.AddSingleton<IModuleStartupCheck>(new TableMappingCheck<TContext, OutboxErrorRecord>("outbox error queue", nameof(ModelBuilderExtensions.AddPolochonOutbox)));
            });
        }

        /// <summary>
        /// Swaps this module's poison queue (the one its inbox came with) for a
        /// <see cref="SqlServerPoisonQueue{TContext}"/> stored in <typeparamref name="TContext"/>'s
        /// database, so the inbox messages the module could not handle survive a restart and can be
        /// inspected, requeued and deleted through <see cref="IPoisonQueueMonitor"/>.
        /// </summary>
        /// <remarks>
        /// <typeparamref name="TContext"/> must map the poison queue table: call
        /// <see cref="ModelBuilderExtensions.AddPolochonPoisonQueue"/> in its <c>OnModelCreating</c>
        /// and add a migration; the mapping is checked when the module initializes. Call it after any
        /// other registration replacing the poison queue (e.g. <c>WithAzureQueueInbox</c>, whose
        /// inbox comes with an Azure poison queue): the last one wins.
        /// </remarks>
        /// <typeparam name="TModule">The module type this builder was created for.</typeparam>
        /// <typeparam name="TContext">The module's EF Core context, which maps the poison queue table.</typeparam>
        /// <param name="builder">The module builder to configure.</param>
        /// <param name="serializerOptions">How integration events are serialized into the table, or <c>null</c> for <see cref="System.Text.Json.JsonSerializerDefaults.General"/>.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IModularModuleBuilder<TModule> WithSqlServerPoisonQueue<TModule, TContext>(
            this IModularModuleBuilder<TModule> builder,
            System.Text.Json.JsonSerializerOptions? serializerOptions = null)
            where TModule : IModularModule
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.ConfigureModule((services, _, _) =>
            {
                services.RemoveAll<IPoisonQueue>();

                services.AddSingleton(sp => new SqlServerPoisonQueue<TContext>(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<ILogger<SqlServerPoisonQueue<TContext>>>(),
                    serializerOptions));
                services.AddSingleton<IPoisonQueue>(sp => sp.GetRequiredService<SqlServerPoisonQueue<TContext>>());
                services.AddSingleton<IModuleStartupCheck>(new TableMappingCheck<TContext, PoisonRecord>("poison queue", nameof(ModelBuilderExtensions.AddPolochonPoisonQueue)));
            });
        }
    }
}
