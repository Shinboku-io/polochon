using Microsoft.EntityFrameworkCore;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Persistence;
using Shop.Notifications.Domain;

namespace Shop.Notifications.Infrastructure
{
    /// <summary>The notifications module's writes: the confirmations its Worker sent.</summary>
    internal sealed class NotificationsUnitOfWork : UnitOfWork<NotificationsDbContext>
    {
        public NotificationsUnitOfWork(IDbContextFactory<NotificationsDbContext> contextFactory, IOutboxWriter outbox, INotificationPublisher notificationPublisher)
            : base(contextFactory, outbox, notificationPublisher)
        {
        }

        // Built over the current Context on each access, so it follows a rollback.
        public GenericRepository<SentConfirmation, Guid> Confirmations => new(Context, confirmation => confirmation.Identifier);
    }
}
