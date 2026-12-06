using Microsoft.EntityFrameworkCore;
using Polochon.Messaging.SqlServer;
using Polochon.Persistence;
using Shop.Notifications.Domain;

namespace Shop.Notifications.Infrastructure
{
    /// <summary>
    /// The notifications database: the confirmations sent, and both queue pairs of the module.
    /// </summary>
    /// <remarks>
    /// No <c>HasDefaultSchema</c>: registered by <c>WithSqlServer</c>, the context's default schema is the
    /// module's name in snake_case, <c>notifications</c>, for its tables and Polochon's alike. A design-time
    /// factory (for <c>dotnet ef</c>) would call <c>UsePolochonModule(NotificationsModule.ModuleName)</c> to
    /// get the same schema.
    /// </remarks>
    internal sealed class NotificationsDbContext : DbContext
    {
        public NotificationsDbContext(DbContextOptions<NotificationsDbContext> options)
            : base(options)
        {
        }

        public DbSet<SentConfirmation> Confirmations => Set<SentConfirmation>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
            => configurationBuilder.AddPolochonConventions();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            _ = modelBuilder.Entity<SentConfirmation>(confirmation => confirmation.HasKey(x => x.Identifier));

            // Both queue pairs (WithSqlServerQueues): the outbox and its error queue, the inbox and its poison queue.
            _ = modelBuilder.AddPolochonQueues();
        }
    }
}
