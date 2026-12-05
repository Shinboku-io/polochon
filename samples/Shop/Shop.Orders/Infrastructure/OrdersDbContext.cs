using Microsoft.EntityFrameworkCore;
using Polochon.Messaging.SqlServer;
using Polochon.Persistence;
using Shop.Orders.Domain;

namespace Shop.Orders.Infrastructure
{
    /// <summary>The orders database, with its outbox and poison queue tables.</summary>
    internal sealed class OrdersDbContext : DbContext
    {
        public OrdersDbContext(DbContextOptions<OrdersDbContext> options)
            : base(options)
        {
        }

        public DbSet<OrderableItem> OrderableItems => Set<OrderableItem>();

        public DbSet<Order> Orders => Set<Order>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
            => configurationBuilder.AddPolochonConventions();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            _ = modelBuilder.HasDefaultSchema("orders");
            _ = modelBuilder.Entity<OrderableItem>(item =>
            {
                _ = item.HasKey(x => x.Identifier);
                _ = item.Property(x => x.Name).HasMaxLength(200);
            });
            _ = modelBuilder.Entity<Order>(order => order.HasKey(x => x.Identifier));

            // Used when the module is declared with a SQL Server outbox and poison queue.
            _ = modelBuilder.AddPolochonOutbox();
            _ = modelBuilder.AddPolochonPoisonQueue();
        }
    }
}
