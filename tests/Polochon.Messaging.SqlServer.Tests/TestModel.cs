using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Modules;
using Polochon.Persistence;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>An integration event carrying a payload to assert on.</summary>
    public sealed record OutboxTestEvent(string Payload) : IIntegrationEvent
    {
        /// <inheritdoc/>
        public Guid Id { get; init; } = Guid.NewGuid();

        /// <inheritdoc/>
        public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    }

    /// <summary>An aggregate exposing <c>AddEvent</c>, so tests can raise integration events.</summary>
    public sealed class OutboxTestAggregate : Entity<Guid>
    {
        /// <summary>Creates an aggregate with a random identifier.</summary>
        public OutboxTestAggregate()
            : base(Guid.NewGuid())
        {
        }

        /// <summary>Creates an aggregate with the given identifier.</summary>
        public OutboxTestAggregate(Guid identifier)
            : base(identifier)
        {
        }

        /// <summary>Raises <paramref name="notification"/>.</summary>
        public void Raise(INotification notification) => AddEvent(notification);
    }

    /// <summary>A module context mapping an aggregate and the outbox table.</summary>
    public sealed class OutboxTestDbContext : DbContext
    {
        /// <summary>The schema both tables live in.</summary>
        public const string Schema = "outbox_tests";

        /// <summary>Creates the context with the given options.</summary>
        public OutboxTestDbContext(DbContextOptions<OutboxTestDbContext> options)
            : base(options)
        {
        }

        /// <summary>The aggregates.</summary>
        public DbSet<OutboxTestAggregate> Aggregates => Set<OutboxTestAggregate>();

        /// <summary>The outbox rows.</summary>
        public DbSet<OutboxRecord> Outbox => Set<OutboxRecord>();

        /// <summary>The error queue table.</summary>
        public DbSet<ErrorRecord> Errors => Set<ErrorRecord>();

        /// <inheritdoc/>
        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
            => configurationBuilder.AddPolochonConventions();

        /// <inheritdoc/>
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            _ = modelBuilder.HasDefaultSchema(Schema);
            _ = modelBuilder.Entity<OutboxTestAggregate>(builder => builder.HasKey(x => x.Identifier));
            _ = modelBuilder.AddPolochonOutbox();
            _ = modelBuilder.AddPolochonErrorQueue();
        }
    }

    /// <summary>A context that does not map the outbox table.</summary>
    public sealed class UnmappedDbContext : DbContext
    {
        /// <summary>Creates the context with the given options.</summary>
        public UnmappedDbContext(DbContextOptions<UnmappedDbContext> options)
            : base(options)
        {
        }
    }

    /// <summary>An error queue recording what it receives.</summary>
    public sealed class RecordingErrorQueue : IErrorQueue
    {
        /// <summary>Every message received, in order.</summary>
        public List<(IIntegrationEvent Message, Exception Exception)> Failures { get; } = [];

        /// <summary>Every unreadable message received, in order.</summary>
        public List<(UnreadableMessage Message, Exception Exception)> Unreadable { get; } = [];

        /// <summary>When set, every write throws, as if the error queue were down.</summary>
        public bool Fail { get; set; }

        /// <inheritdoc/>
        public ValueTask PublishFailedMessageAsync(IIntegrationEvent message, Exception exception, CancellationToken cancellationToken)
        {
            ThrowIfFailing();
            Failures.Add((message, exception));
            return ValueTask.CompletedTask;
        }

        /// <inheritdoc/>
        public ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
        {
            ThrowIfFailing();
            Unreadable.Add((message, exception));
            return ValueTask.CompletedTask;
        }

        private void ThrowIfFailing()
        {
            if (Fail)
            {
                throw new InvalidOperationException("Error queue down.");
            }
        }
    }

    /// <summary>A module whose default persistence is in-memory, for registration tests.</summary>
    public sealed class OutboxTestModule : ModuleBase
    {
        /// <summary>Creates the module.</summary>
        public OutboxTestModule()
            : base("outbox-test", [typeof(OutboxTestModule).Assembly])
        {
        }

        /// <inheritdoc/>
        protected override void ConfigureAdditionalServices(IServiceCollection services)
            => services.AddDbContextFactory<OutboxTestDbContext>(options => options.UseInMemoryDatabase("outbox-test-module"), ServiceLifetime.Scoped);
    }
}
