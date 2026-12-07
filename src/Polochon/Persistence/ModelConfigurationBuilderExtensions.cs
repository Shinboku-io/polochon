using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Persistence
{
    /// <summary>
    /// Polochon's EF Core conventions, added once per <c>DbContext</c> in its
    /// <c>ConfigureConventions</c>.
    /// </summary>
    public static class ModelConfigurationBuilderExtensions
    {
        /// <summary>
        /// Adds Polochon's conventions to the model: every entity raising events or worker messages
        /// (<see cref="IDomainEventSource"/>, <see cref="IIntegrationEventSource"/>,
        /// <see cref="IWorkerMessageSource"/>, e.g. an <c>Entity&lt;TIdentifier&gt;</c> aggregate) gets its
        /// <c>DomainEvents</c>, <c>IntegrationEvents</c> and <c>WorkerMessages</c> collections ignored,
        /// wherever and whenever it is declared - so
        /// no aggregate needs <see cref="EntityTypeBuilderExtensions.IgnoreRaisedEvents{TEntity}"/>.
        /// </summary>
        /// <example>
        /// <code>
        /// protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        ///     => configurationBuilder.AddPolochonConventions();
        /// </code>
        /// </example>
        /// <param name="configurationBuilder">The builder passed to the context's <c>ConfigureConventions</c>.</param>
        /// <returns>The same builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configurationBuilder"/> is <c>null</c>.</exception>
        public static ModelConfigurationBuilder AddPolochonConventions(this ModelConfigurationBuilder configurationBuilder)
        {
            ArgumentNullException.ThrowIfNull(configurationBuilder);

            configurationBuilder.Conventions.Add(_ => new RaisedEventsConvention());
            return configurationBuilder;
        }

        /// <summary>Ignores the raised-event and raised-worker-message collections of every entity type that has them.</summary>
        private sealed class RaisedEventsConvention : IEntityTypeAddedConvention
        {
            public void ProcessEntityTypeAdded(IConventionEntityTypeBuilder entityTypeBuilder, IConventionContext<IConventionEntityTypeBuilder> context)
            {
                var type = entityTypeBuilder.Metadata.ClrType;

                if (typeof(IDomainEventSource).IsAssignableFrom(type))
                {
                    _ = entityTypeBuilder.Ignore(nameof(IDomainEventSource.DomainEvents));
                }

                if (typeof(IIntegrationEventSource).IsAssignableFrom(type))
                {
                    _ = entityTypeBuilder.Ignore(nameof(IIntegrationEventSource.IntegrationEvents));
                }

                if (typeof(IWorkerMessageSource).IsAssignableFrom(type))
                {
                    _ = entityTypeBuilder.Ignore(nameof(IWorkerMessageSource.WorkerMessages));
                }
            }
        }
    }
}
