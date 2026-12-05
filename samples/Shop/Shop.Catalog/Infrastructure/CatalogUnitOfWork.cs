using Microsoft.EntityFrameworkCore;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Persistence;
using Shop.Catalog.Domain;

namespace Shop.Catalog.Infrastructure
{
    /// <summary>The catalog's writes: its repositories, committed with their integration events.</summary>
    internal sealed class CatalogUnitOfWork : UnitOfWork<CatalogDbContext>
    {
        public CatalogUnitOfWork(IDbContextFactory<CatalogDbContext> contextFactory, IOutboxWriter outbox, INotificationPublisher notificationPublisher)
            : base(contextFactory, outbox, notificationPublisher)
        {
        }

        // Built over the current Context on each access, so it follows a rollback.
        public GenericRepository<Item, Guid> Items => new(Context, item => item.Identifier);
    }
}
