using Microsoft.EntityFrameworkCore;
using Polochon.Messaging.SqlServer;
using Polochon.Persistence;
using Shop.Catalog.Domain;

namespace Shop.Catalog.Infrastructure
{
    /// <summary>The catalog's database, with its outbox and poison queue tables.</summary>
    internal sealed class CatalogDbContext : DbContext
    {
        public CatalogDbContext(DbContextOptions<CatalogDbContext> options)
            : base(options)
        {
        }

        public DbSet<Item> Items => Set<Item>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
            => configurationBuilder.AddPolochonConventions();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            _ = modelBuilder.HasDefaultSchema("catalog");
            _ = modelBuilder.Entity<Item>(item =>
            {
                _ = item.HasKey(x => x.Identifier);
                _ = item.Property(x => x.Name).HasMaxLength(200);
            });

            // Used when the module is declared with a SQL Server outbox and poison queue.
            _ = modelBuilder.AddPolochonOutbox();
            _ = modelBuilder.AddPolochonPoisonQueue();
        }
    }
}
