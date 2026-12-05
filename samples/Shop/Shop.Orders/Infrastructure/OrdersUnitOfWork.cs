using Microsoft.EntityFrameworkCore;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Persistence;
using Shop.Orders.Domain;

namespace Shop.Orders.Infrastructure
{
    /// <summary>The orders module's writes: its repositories, committed with their integration events.</summary>
    internal sealed class OrdersUnitOfWork : UnitOfWork<OrdersDbContext>
    {
        public OrdersUnitOfWork(IDbContextFactory<OrdersDbContext> contextFactory, IOutboxWriter outbox, INotificationPublisher notificationPublisher)
            : base(contextFactory, outbox, notificationPublisher)
        {
        }

        // Built over the current Context on each access, so they follow a rollback.
        public GenericRepository<OrderableItem, Guid> OrderableItems => new(Context, item => item.Identifier);

        public GenericRepository<Order, Guid> Orders => new(Context, order => order.Identifier);
    }
}
