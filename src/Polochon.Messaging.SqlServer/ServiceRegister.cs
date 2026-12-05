using System.Text.Json;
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
    /// Lets a module swap its default in-memory <see cref="IOutbox"/> (see <c>MemoryOutbox</c>) and
    /// <see cref="IPoisonQueue"/> for durable ones stored in its own SQL Server database. They are
    /// the module's infrastructure: give them on its declaration (<c>p.Declare</c>), or on its host
    /// builder (<c>p.Host</c>) for a local module.
    /// </summary>
    public static class ServiceRegister
    {
        /// <summary>
        /// Swaps a module's poison queue (the one its durable inbox came with) for a
        /// <see cref="SqlServerPoisonQueue{TContext}"/> stored in <typeparamref name="TContext"/>'s
        /// database, so the inbox messages the module could not handle survive a restart and can be
        /// inspected, requeued and deleted through <see cref="IPoisonQueueMonitor"/>.
        /// </summary>
        /// <remarks>
        /// <typeparamref name="TContext"/> must map the poison queue table: call
        /// <see cref="ModelBuilderExtensions.AddPolochonPoisonQueue"/> in its <c>OnModelCreating</c>
        /// and add a migration; the mapping is checked when the module initializes. Call it after the
        /// durable inbox (e.g. <c>WithAzureQueueInbox</c>, whose inbox comes with an Azure poison
        /// queue): the last one wins.
        /// </remarks>
        /// <typeparam name="TContext">The module's EF Core context, which maps the poison queue table.</typeparam>
        /// <param name="builder">The module's declaration, once its durable inbox is chosen.</param>
        /// <param name="serializerOptions">How integration events are serialized into the table, or <c>null</c> for <see cref="JsonSerializerDefaults.General"/>.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IDurableModuleDeclaration WithSqlServerPoisonQueue<TContext>(
            this IDurableModuleDeclaration builder,
            JsonSerializerOptions? serializerOptions = null)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.ConfigureInfrastructure((services, _, _) => AddSqlServerPoisonQueue<TContext>(services, serializerOptions));
        }

        /// <summary>
        /// Swaps a local module's poison queue for a <see cref="SqlServerPoisonQueue{TContext}"/>
        /// stored in <typeparamref name="TContext"/>'s database - see
        /// <see cref="WithSqlServerPoisonQueue{TContext}(IDurableModuleDeclaration, JsonSerializerOptions?)"/>.
        /// A declared module gets it on its declaration instead.
        /// </summary>
        /// <typeparam name="TContext">The module's EF Core context, which maps the poison queue table.</typeparam>
        /// <param name="builder">The local module's host builder.</param>
        /// <param name="serializerOptions">How integration events are serialized into the table, or <c>null</c> for <see cref="JsonSerializerDefaults.General"/>.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IHostedModuleBuilder WithSqlServerPoisonQueue<TContext>(
            this IHostedModuleBuilder builder,
            JsonSerializerOptions? serializerOptions = null)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.ConfigureModule((services, _, _) => AddSqlServerPoisonQueue<TContext>(services, serializerOptions));
        }

        private static void AddSqlServerPoisonQueue<TContext>(IServiceCollection services, JsonSerializerOptions? serializerOptions)
            where TContext : DbContext
        {
            services.RemoveAll<IPoisonQueue>();

            _ = services.AddSingleton(sp => new SqlServerPoisonQueue<TContext>(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<ILogger<SqlServerPoisonQueue<TContext>>>(),
                serializerOptions));
            _ = services.AddSingleton<IPoisonQueue>(sp => sp.GetRequiredService<SqlServerPoisonQueue<TContext>>());
            _ = services.AddSingleton<IModuleStartupCheck>(new TableMappingCheck<TContext, PoisonRecord>("poison queue", nameof(ModelBuilderExtensions.AddPolochonPoisonQueue)));
        }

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
