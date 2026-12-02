using Microsoft.EntityFrameworkCore;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Persistence
{
    /// <summary>
    /// An <see cref="IOutboxWriter"/> that stores integration events in the module's own database,
    /// in the same transaction as the data whose change raised them. When a module's outbox
    /// implements it, <see cref="UnitOfWork{TContext}"/> adds its integration events to the context
    /// before <c>SaveChanges</c> instead of publishing them after it: they are then saved if, and
    /// only if, the change that raised them is.
    /// </summary>
    public interface ITransactionalOutboxWriter : IOutboxWriter
    {
        /// <summary>
        /// Adds <paramref name="messages"/> to <paramref name="context"/>, to be saved by its next
        /// <c>SaveChanges</c>. Saves nothing itself.
        /// </summary>
        /// <param name="context">The unit of work's context, about to be saved.</param>
        /// <param name="messages">The integration events raised in the unit of work.</param>
        void AddToContext(DbContext context, IReadOnlyCollection<IIntegrationEvent> messages);

        /// <summary>
        /// Signals that a <c>SaveChanges</c> including messages added by <see cref="AddToContext"/>
        /// has committed, so they can be relayed without waiting for the next scheduled read.
        /// </summary>
        void NotifyCommitted();
    }
}
