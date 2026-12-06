using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Polochon.Persistence.SqlServer
{
    /// <summary>Ties a context's options to the Polochon module the context belongs to.</summary>
    public static class DbContextOptionsBuilderExtensions
    {
        /// <summary>
        /// Makes the context's default schema the module's name in snake_case (<c>OrderHistory</c> →
        /// <c>order_history</c>), unless <c>OnModelCreating</c> sets one with <c>HasDefaultSchema</c>.
        /// <c>WithSqlServer</c> calls it for the module it is given; call it in the context's design-time
        /// factory (<c>IDesignTimeDbContextFactory</c>), so migrations use the schema the module uses.
        /// </summary>
        /// <example>
        /// <code>
        /// public OrdersDbContext CreateDbContext(string[] args)
        ///     => new(new DbContextOptionsBuilder&lt;OrdersDbContext&gt;()
        ///         .UseSqlServer(connectionString)
        ///         .UsePolochonModule(OrdersModule.ModuleName)
        ///         .Options);
        /// </code>
        /// </example>
        /// <param name="builder">The context's options builder.</param>
        /// <param name="moduleName">The module's name, as given to its <c>ModuleBase</c> constructor.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"><paramref name="moduleName"/> is empty, or has no ASCII letter or digit.</exception>
        public static DbContextOptionsBuilder UsePolochonModule(this DbContextOptionsBuilder builder, string moduleName)
        {
            ArgumentNullException.ThrowIfNull(builder);

            ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(new PolochonModuleOptionsExtension(moduleName));
            return builder;
        }

        /// <inheritdoc cref="UsePolochonModule(DbContextOptionsBuilder, string)"/>
        /// <typeparam name="TContext">The context's type.</typeparam>
        public static DbContextOptionsBuilder<TContext> UsePolochonModule<TContext>(this DbContextOptionsBuilder<TContext> builder, string moduleName)
            where TContext : DbContext
            => (DbContextOptionsBuilder<TContext>)UsePolochonModule((DbContextOptionsBuilder)builder, moduleName);
    }
}
