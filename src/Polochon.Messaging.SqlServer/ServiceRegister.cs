using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Modules;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Lets a module swap its default in-memory queue pairs for durable ones stored in its own SQL
    /// Server database: the <see cref="IOutbox"/> and its error queue (see <c>MemoryOutbox</c>), the
    /// <see cref="IInbox"/> and its <see cref="IPoisonQueue"/> (see <c>MemoryInbox</c>), or both; and give
    /// its declaration a worker inbox pair in that database. They are the module's infrastructure: give
    /// them on its declaration (<c>p.Declare</c>), or on its host builder (<c>p.Host</c>) for a local module.
    /// </summary>
    /// <remarks>
    /// Each queue reports where it is (a <see cref="QueueLocation"/>: server, database, schema and
    /// table), so the host refuses to start when two modules use the same table.
    /// </remarks>
    public static class ServiceRegister
    {
        /// <summary>The log category of a SQL Server worker inbox.</summary>
        private const string WorkerInboxLogCategory = "Polochon.Messaging.SqlServer.WorkerInbox";

        /// <summary>The log category of a SQL Server worker poison queue.</summary>
        private const string WorkerPoisonQueueLogCategory = "Polochon.Messaging.SqlServer.WorkerPoisonQueue";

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
        public static IModuleDeclaration WithSqlServerOutbox<TContext>(
            this IModuleDeclaration builder,
            SqlServerOutboxOptions? options = null)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.ConfigureInfrastructure(SqlServerOutboxRegistration<TContext>(options));
        }

        /// <summary>
        /// Swaps a local module's default in-memory <see cref="IOutbox"/> and its error queue for a
        /// <see cref="SqlServerOutbox{TContext}"/> and its <see cref="SqlServerOutboxErrorQueue{TContext}"/> -
        /// see <see cref="WithSqlServerOutbox{TContext}(IModuleDeclaration, SqlServerOutboxOptions?)"/>.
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

        /// <summary>
        /// Gives a declared module a <see cref="SqlServerInbox{TContext}"/> and its
        /// <see cref="SqlServerPoisonQueue{TContext}"/>, both stored in <typeparamref name="TContext"/>'s
        /// database, e.g.
        /// <c>p.Declare&lt;SalesModule&gt;(m => m.WithSqlServerInbox&lt;SalesDbContext&gt;().WithSqlServer&lt;SalesDbContext&gt;(connectionString))</c>.
        /// The inbox and its poison queue are a pair: the inbox dead-letters to the SQL Server poison queue.
        /// </summary>
        /// <remarks>
        /// <typeparamref name="TContext"/> must map the inbox and poison tables: call
        /// <see cref="ModelBuilderExtensions.AddPolochonInbox"/> (or <see cref="ModelBuilderExtensions.AddPolochonQueues"/>)
        /// in its <c>OnModelCreating</c> and add a migration, and the declaration must register the
        /// context's persistence (e.g. <c>WithSqlServer</c>): processes relaying events to the module
        /// write to its inbox table too. The mapping is checked when the module initializes: a missing
        /// one fails the host's startup.
        /// </remarks>
        /// <typeparam name="TContext">The module's EF Core context, which maps the inbox and poison tables.</typeparam>
        /// <param name="builder">The module's declaration.</param>
        /// <param name="options">Leases, delays and batch size, or <c>null</c> for the defaults.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="SqlServerInboxOptions"/>.</exception>
        public static IModuleDeclaration WithSqlServerInbox<TContext>(
            this IModuleDeclaration builder,
            SqlServerInboxOptions? options = null)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            var effectiveOptions = options ?? new SqlServerInboxOptions();

            // Fail at registration, not when the module first resolves its inbox.
            effectiveOptions.Validate();

            return builder
                .ConfigureInfrastructure((services, module, hostServices) => AddSqlServerInboxPair<TContext>(services, module.Name, effectiveOptions))
                .WithDurableInbox(sp => sp.GetRequiredService<SqlServerInbox<TContext>>());
        }

        /// <summary>
        /// Gives a declared module both queue pairs in <typeparamref name="TContext"/>'s database: the inbox and its poison queue (<see cref="WithSqlServerInbox{TContext}(IModuleDeclaration, SqlServerInboxOptions?)"/>),
        /// the outbox and its error queue (<see cref="WithSqlServerOutbox{TContext}(IModuleDeclaration, SqlServerOutboxOptions?)"/>).
        /// </summary>
        /// <remarks>
        /// <typeparamref name="TContext"/> must map the four tables: call
        /// <see cref="ModelBuilderExtensions.AddPolochonQueues"/> in its <c>OnModelCreating</c> and add a migration.
        /// </remarks>
        /// <typeparam name="TContext">The module's EF Core context, which maps the queue tables.</typeparam>
        /// <param name="builder">The module's declaration.</param>
        /// <param name="outbox">The outbox's options, or <c>null</c> for the defaults.</param>
        /// <param name="inbox">The inbox's options, or <c>null</c> for the defaults.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="outbox"/> or <paramref name="inbox"/> is invalid.</exception>
        public static IModuleDeclaration WithSqlServerQueues<TContext>(
            this IModuleDeclaration builder,
            SqlServerOutboxOptions? outbox = null,
            SqlServerInboxOptions? inbox = null)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            var outboxOptions = outbox ?? new SqlServerOutboxOptions();
            outboxOptions.Validate();

            return builder.WithSqlServerInbox<TContext>(inbox).WithSqlServerOutbox<TContext>(outboxOptions);
        }

        /// <summary>
        /// Gives a declared module a worker inbox and its poison queue, both stored in
        /// <typeparamref name="TContext"/>'s database, e.g.
        /// <c>m.WithWorker(w => w.WithSqlServerInbox&lt;SalesDbContext&gt;())</c>: registered in the module's
        /// container as keyed services (<see cref="PolochonQueueKeys.Worker"/>). The worker inbox dead-letters
        /// to the worker poison table, in the same statement.
        /// </summary>
        /// <remarks>
        /// <typeparamref name="TContext"/> must map the worker inbox and worker poison tables: call
        /// <see cref="ModelBuilderExtensions.AddPolochonWorkerInbox"/> in its <c>OnModelCreating</c> and add a
        /// migration, and the declaration must register the context's persistence (e.g. <c>WithSqlServer</c>):
        /// the processes relaying the module's outbox write to the worker inbox table too. The worker inbox
        /// behaves as a <see cref="SqlServerInbox{TContext}"/>, over its own tables. The mapping is checked
        /// when the module initializes: a missing one fails the host's startup.
        /// </remarks>
        /// <typeparam name="TContext">The module's EF Core context, which maps the worker inbox and worker poison tables.</typeparam>
        /// <param name="builder">The module's worker inbox declaration.</param>
        /// <param name="options">Leases, delays and batch size, or <c>null</c> for the defaults.</param>
        /// <returns>The worker inbox declaration, now durable.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="SqlServerInboxOptions"/>.</exception>
        public static IDurableWorkerDeclaration WithSqlServerInbox<TContext>(
            this IWorkerDeclaration builder,
            SqlServerInboxOptions? options = null)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            var effectiveOptions = options ?? new SqlServerInboxOptions();
            effectiveOptions.Validate();

            return builder
                .ConfigureInfrastructure((services, module, hostServices) => AddSqlServerWorkerPair<TContext>(services, module.Name, effectiveOptions))
                .WithDurableInbox(sp => sp.GetRequiredService<SqlServerInboxCore<TContext, WorkerInboxRecord, WorkerPoisonRecord>>());
        }

        /// <summary>
        /// Gives a local module (hosted, not declared) a <see cref="SqlServerInbox{TContext}"/> and its
        /// <see cref="SqlServerPoisonQueue{TContext}"/> - see
        /// <see cref="WithSqlServerInbox{TContext}(IModuleDeclaration, SqlServerInboxOptions?)"/>. A declared
        /// module gets its inbox from its declaration instead.
        /// </summary>
        /// <typeparam name="TContext">The module's EF Core context, which maps the inbox and poison tables.</typeparam>
        /// <param name="builder">The local module's host builder.</param>
        /// <param name="options">Leases, delays and batch size, or <c>null</c> for the defaults.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="SqlServerInboxOptions"/>.</exception>
        public static IHostedModuleBuilder WithSqlServerInbox<TContext>(
            this IHostedModuleBuilder builder,
            SqlServerInboxOptions? options = null)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            var effectiveOptions = options ?? new SqlServerInboxOptions();
            effectiveOptions.Validate();

            return builder.ConfigureModule((services, module, hostServices) =>
            {
                AddSqlServerInboxPair<TContext>(services, module.Name, effectiveOptions);
                services.RemoveAll<IInbox>();
                _ = services.AddSingleton<IInbox>(sp => sp.GetRequiredService<SqlServerInbox<TContext>>());
            });
        }

        /// <summary>
        /// Gives a local module both queue pairs in <typeparamref name="TContext"/>'s database - see
        /// <see cref="WithSqlServerQueues{TContext}(IModuleDeclaration, SqlServerOutboxOptions?, SqlServerInboxOptions?)"/>.
        /// A declared module gets them from its declaration instead.
        /// </summary>
        /// <typeparam name="TContext">The module's EF Core context, which maps the queue tables.</typeparam>
        /// <param name="builder">The local module's host builder.</param>
        /// <param name="outbox">The outbox's options, or <c>null</c> for the defaults.</param>
        /// <param name="inbox">The inbox's options, or <c>null</c> for the defaults.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="outbox"/> or <paramref name="inbox"/> is invalid.</exception>
        public static IHostedModuleBuilder WithSqlServerQueues<TContext>(
            this IHostedModuleBuilder builder,
            SqlServerOutboxOptions? outbox = null,
            SqlServerInboxOptions? inbox = null)
            where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(builder);

            var outboxOptions = outbox ?? new SqlServerOutboxOptions();
            outboxOptions.Validate();

            return builder.WithSqlServerInbox<TContext>(inbox).WithSqlServerOutbox<TContext>(outboxOptions);
        }

        // The inbox and its poison queue, as a pair in the same database, and where both tables are.
        private static void AddSqlServerInboxPair<TContext>(IServiceCollection services, string moduleName, SqlServerInboxOptions options)
            where TContext : DbContext
        {
            services.RemoveAll<IPoisonQueue>();
            services.RemoveAll<SqlServerInbox<TContext>>();
            services.RemoveAll<SqlServerPoisonQueue<TContext>>();
            SqlServerQueueLocation.RemoveStale(services, ModuleQueue.Inbox, ModuleQueue.PoisonQueue);

            _ = services.AddSingleton(sp => new SqlServerInbox<TContext>(
                sp.GetRequiredService<IServiceScopeFactory>(),
                options,
                sp.GetRequiredService<ILogger<SqlServerInbox<TContext>>>(),
                sp.GetService<TimeProvider>()));
            _ = services.AddSingleton(sp => new SqlServerPoisonQueue<TContext>(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<ILogger<SqlServerPoisonQueue<TContext>>>(),
                options.SerializerOptions));
            _ = services.AddSingleton<IPoisonQueue>(sp => sp.GetRequiredService<SqlServerPoisonQueue<TContext>>());
            _ = services.AddSingleton<IModuleStartupCheck>(new TableMappingCheck<TContext, InboxRecord>("inbox", nameof(ModelBuilderExtensions.AddPolochonInbox)));
            _ = services.AddSingleton<IModuleStartupCheck>(new TableMappingCheck<TContext, PoisonRecord>("poison queue", nameof(ModelBuilderExtensions.AddPolochonInbox)));
            SqlServerQueueLocation.Add<TContext, InboxRecord>(services, ModuleQueue.Inbox, moduleName);
            SqlServerQueueLocation.Add<TContext, PoisonRecord>(services, ModuleQueue.PoisonQueue, moduleName);
        }

        // The worker inbox and its poison queue, as a pair in the same database, the poison queue keyed, and where both tables are.
        private static void AddSqlServerWorkerPair<TContext>(IServiceCollection services, string moduleName, SqlServerInboxOptions options)
            where TContext : DbContext
        {
            const string MappingCall = nameof(ModelBuilderExtensions.AddPolochonWorkerInbox);

            services.RemoveAllKeyed<IPoisonQueue>(PolochonQueueKeys.Worker);
            services.RemoveAll<SqlServerInboxCore<TContext, WorkerInboxRecord, WorkerPoisonRecord>>();
            SqlServerQueueLocation.RemoveStale(services, ModuleQueue.WorkerInbox, ModuleQueue.WorkerPoisonQueue);

            _ = services.AddSingleton(sp => new SqlServerInboxCore<TContext, WorkerInboxRecord, WorkerPoisonRecord>(
                sp.GetRequiredService<IServiceScopeFactory>(),
                options,
                sp.GetRequiredService<ILoggerFactory>().CreateLogger(WorkerInboxLogCategory),
                sp.GetService<TimeProvider>() ?? TimeProvider.System,
                MappingCall));
            _ = services.AddKeyedSingleton<IPoisonQueue>(PolochonQueueKeys.Worker, (sp, _) => new SqlServerPoisonQueueCore<TContext, WorkerPoisonRecord>(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger(WorkerPoisonQueueLogCategory),
                options.SerializerOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.General),
                MappingCall));
            _ = services.AddSingleton<IModuleStartupCheck>(new TableMappingCheck<TContext, WorkerInboxRecord>("worker inbox", MappingCall));
            _ = services.AddSingleton<IModuleStartupCheck>(new TableMappingCheck<TContext, WorkerPoisonRecord>("worker poison queue", MappingCall));
            SqlServerQueueLocation.Add<TContext, WorkerInboxRecord>(services, ModuleQueue.WorkerInbox, moduleName);
            SqlServerQueueLocation.Add<TContext, WorkerPoisonRecord>(services, ModuleQueue.WorkerPoisonQueue, moduleName);
        }

        private static Action<IServiceCollection, IModularModule, IServiceProvider> SqlServerOutboxRegistration<TContext>(SqlServerOutboxOptions? options)
            where TContext : DbContext
        {
            var effectiveOptions = options ?? new SqlServerOutboxOptions();

            // Fail at registration, not when the module first resolves its outbox.
            effectiveOptions.Validate();

            return (services, module, hostServices) =>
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
                SqlServerQueueLocation.RemoveStale(services, ModuleQueue.Outbox, ModuleQueue.OutboxErrors);
                SqlServerQueueLocation.Add<TContext, OutboxRecord>(services, ModuleQueue.Outbox, module.Name);
                SqlServerQueueLocation.Add<TContext, OutboxErrorRecord>(services, ModuleQueue.OutboxErrors, module.Name);
            };
        }
    }
}
