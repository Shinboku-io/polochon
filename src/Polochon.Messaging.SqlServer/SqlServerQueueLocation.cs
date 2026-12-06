using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Where one of a module's SQL Server queues is (<see cref="QueueLocation"/>): its server, database,
    /// schema and table, read when the host starts from the module's context - its connection string,
    /// without opening it, and its model's names. Never includes a credential.
    /// </summary>
    internal abstract class SqlServerQueueLocation
    {
        /// <summary>The technology the locations of SQL Server queues report.</summary>
        public const string Technology = "SQL Server";

        protected SqlServerQueueLocation(ModuleQueue queue, string moduleName)
        {
            Queue = queue;
            ModuleName = moduleName;
        }

        /// <summary>Gets which of the module's queues it is.</summary>
        public ModuleQueue Queue { get; }

        /// <summary>Gets the module's name.</summary>
        public string ModuleName { get; }

        /// <summary>
        /// Registers the location of <typeparamref name="TRecord"/>'s table as one of the module's
        /// <see cref="QueueLocation"/>s, resolved from its services when first asked for.
        /// </summary>
        public static void Add<TContext, TRecord>(IServiceCollection services, ModuleQueue queue, string moduleName)
            where TContext : DbContext
            => services.Add(ServiceDescriptor.Singleton(typeof(QueueLocation), new SqlServerQueueLocation<TContext, TRecord>(queue, moduleName).Resolve));

        /// <summary>
        /// Removes the locations registered for <paramref name="queues"/> - by any queue implementation -
        /// so a queue registered again replaces where it was said to be, never another queue's location.
        /// </summary>
        public static void RemoveStale(IServiceCollection services, params ModuleQueue[] queues)
        {
            foreach (var stale in services.Where(x => x.ServiceType == typeof(QueueLocation) && Located(x) is { } queue && queues.Contains(queue)).ToList())
            {
                _ = services.Remove(stale);
            }
        }

        /// <summary>
        /// The server part of an address: the connection string's data source, without a <c>tcp:</c>
        /// prefix or the default port, so the usual spellings of one server compare equal.
        /// </summary>
        internal static string Server(string? dataSource)
        {
            var server = (dataSource ?? string.Empty).Trim();
            if (server.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
            {
                server = server[4..];
            }

            if (server.EndsWith(",1433", StringComparison.Ordinal))
            {
                server = server[..^5];
            }

            return server.Length == 0 ? "(local)" : server;
        }

        private static ModuleQueue? Located(ServiceDescriptor descriptor)
            => descriptor.ImplementationInstance is QueueLocation location ? location.Queue
                : descriptor.ImplementationFactory?.Target is SqlServerQueueLocation sql ? sql.Queue
                : null;
    }

    /// <summary>The location of <typeparamref name="TRecord"/>'s table, mapped in <typeparamref name="TContext"/>.</summary>
    /// <typeparam name="TContext">The module's EF Core context.</typeparam>
    /// <typeparam name="TRecord">The queue table's record type.</typeparam>
    internal sealed class SqlServerQueueLocation<TContext, TRecord> : SqlServerQueueLocation
        where TContext : DbContext
    {
        public SqlServerQueueLocation(ModuleQueue queue, string moduleName)
            : base(queue, moduleName)
        {
        }

        /// <summary>
        /// Reads the table's location from the module's services. When the context cannot tell (it
        /// cannot be created yet, e.g. its connection string depends on a request, or it is not a SQL
        /// Server context), the address names the module, so it never matches another module's.
        /// </summary>
        public object Resolve(IServiceProvider moduleServices)
        {
            try
            {
                using var scope = moduleServices.CreateScope();
                if (scope.ServiceProvider.GetService<IDbContextFactory<TContext>>() is { } factory)
                {
                    using var context = factory.CreateDbContext();
                    var entity = context.Model.FindEntityType(typeof(TRecord));
                    if (entity?.GetTableName() is { } table)
                    {
                        var connection = context.Database.GetDbConnection();
                        var database = string.IsNullOrEmpty(connection.Database) ? "(default)" : connection.Database;
                        return new QueueLocation(Queue, Technology, $"{Server(connection.DataSource)}/{database}/{entity.GetSchema() ?? "dbo"}.{table}");
                    }
                }
            }
            catch (Exception)
            {
                // Whatever the cause (a connection string resolved per request, a non-relational provider),
                // never fail the startup check for it: fall through to an address of the module's own.
            }

            return new QueueLocation(Queue, Technology, $"(unresolved: module '{ModuleName}')/{typeof(TRecord).Name}");
        }
    }
}
