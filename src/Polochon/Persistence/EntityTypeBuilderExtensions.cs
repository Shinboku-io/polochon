using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Persistence
{
    /// <summary>
    /// EF Core model-building helpers for <see cref="Entity{TIdentifier}"/>-derived aggregate roots.
    /// </summary>
    public static class EntityTypeBuilderExtensions
    {
        /// <summary>
        /// Ignores <see cref="IDomainEventSource.DomainEvents"/> and
        /// <see cref="IIntegrationEventSource.IntegrationEvents"/> (and <see cref="IWorkerMessageSource.WorkerMessages"/>
        /// when the aggregate raises worker messages) on one aggregate. Replaced by
        /// <see cref="ModelConfigurationBuilderExtensions.AddPolochonConventions"/>, which ignores them
        /// on every aggregate at once.
        /// </summary>
        /// <typeparam name="TEntity">The aggregate type.</typeparam>
        /// <param name="builder">The aggregate's entity type builder.</param>
        /// <returns>The same builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        [Obsolete("Call configurationBuilder.AddPolochonConventions() once in the DbContext's ConfigureConventions instead: it ignores the raised-event collections of every aggregate, wherever it is declared. This method will be removed in a later version.")]
        public static EntityTypeBuilder<TEntity> IgnoreRaisedEvents<TEntity>(this EntityTypeBuilder<TEntity> builder)
            where TEntity : class, IDomainEventSource, IIntegrationEventSource
        {
            ArgumentNullException.ThrowIfNull(builder);

            builder.Ignore(entity => entity.DomainEvents);
            builder.Ignore(entity => entity.IntegrationEvents);
            if (typeof(IWorkerMessageSource).IsAssignableFrom(typeof(TEntity)))
            {
                builder.Ignore(nameof(IWorkerMessageSource.WorkerMessages));
            }

            return builder;
        }
    }
}
