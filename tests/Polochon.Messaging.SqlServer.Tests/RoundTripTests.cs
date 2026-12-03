using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Mediation;
using Polochon.Persistence;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Tests for <see cref="SqlServerOutbox{TContext}.Validate"/>: an event that would not be read
    /// back unchanged is invalid, so the unit of work committing it throws and saves nothing.
    /// </summary>
    public sealed class RoundTripTests : IDisposable
    {
        private const string Secret = "personal-data-that-must-not-be-logged";

        // xunit creates one instance per test: each test gets its own in-memory database.
        private readonly ServiceProvider provider;

        /// <summary>Creates the test's services, over a database of its own.</summary>
        public RoundTripTests()
        {
            var services = new ServiceCollection();
            _ = services.AddDbContextFactory<OutboxTestDbContext>(o => o.UseInMemoryDatabase($"round-trip-{Guid.NewGuid():N}"));
            _ = services.AddDispatcher(Type.EmptyTypes);
            provider = services.BuildServiceProvider();
        }

        /// <inheritdoc/>
        public void Dispose() => provider.Dispose();

        /// <summary>An event that round-trips cleanly is valid, and saved with its changes.</summary>
        [Fact(DisplayName = "An event that round-trips is valid and saved")]
        public async Task EventThatRoundTripsIsSaved()
        {
            Assert.True(CreateOutbox().Validate(new OutboxTestEvent("fine")).IsValid);

            await CommitAsync(new OutboxTestEvent("fine"));

            Assert.Equal((1, 1), await CountAsync());
        }

        /// <summary>
        /// A value lost when read back (a property with a private setter) makes the event invalid:
        /// the commit throws, naming the property's path but not its value, and nothing is saved.
        /// </summary>
        [Fact(DisplayName = "An event losing a value fails the commit, names the path, never the value, and saves nothing")]
        public async Task EventLosingAValueFailsTheCommit()
        {
            var validation = CreateOutbox().Validate(LossyEvent.With(Secret));
            var exception = await Assert.ThrowsAsync<InvalidIntegrationEventException>(() => CommitAsync(LossyEvent.With(Secret)));

            Assert.False(validation.IsValid);
            Assert.Equal(["$.Secret"], validation.Paths);
            Assert.Null(validation.Payload);
            Assert.Contains(nameof(LossyEvent), exception.Message, StringComparison.Ordinal);
            Assert.Contains("$.Secret", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Secret, exception.ToString(), StringComparison.Ordinal);
            Assert.Equal(Secret, ((LossyEvent)exception.IntegrationEvent).Secret);
            Assert.Equal((0, 0), await CountAsync());
        }

        /// <summary>With the debug option, a failed validation carries the full payload.</summary>
        [Fact(DisplayName = "IncludePayloadInValidationErrors puts the full payload in a failed validation")]
        public void IncludePayloadPutsThePayloadInTheValidation()
        {
            var validation = CreateOutbox(includePayload: true).Validate(LossyEvent.With(Secret));

            Assert.Contains(Secret, validation.Payload, StringComparison.Ordinal);
        }

        /// <summary>An event that cannot be read back at all (an abstract-typed property) is invalid.</summary>
        [Fact(DisplayName = "An event that cannot be read back is invalid")]
        public async Task EventThatCannotBeReadBackIsInvalid()
        {
            var validation = CreateOutbox().Validate(new ShapeEvent(new Square { Sides = 4 }));

            Assert.False(validation.IsValid);
            Assert.Contains("cannot be read back", validation.Reason, StringComparison.Ordinal);
            _ = await Assert.ThrowsAsync<InvalidIntegrationEventException>(() => CommitAsync(new ShapeEvent(new Square { Sides = 4 })));
            Assert.Equal((0, 0), await CountAsync());
        }

        /// <summary>Directly published events are checked too, before anything is stored.</summary>
        [Fact(DisplayName = "PublishMessageAsync rejects an invalid event before storing it")]
        public async Task PublishMessageAsyncRejectsAnInvalidEvent()
        {
            _ = await Assert.ThrowsAsync<InvalidIntegrationEventException>(
                () => CreateOutbox().PublishMessageAsync(LossyEvent.With(Secret), CancellationToken.None).AsTask());

            Assert.Equal((0, 0), await CountAsync());
        }

        private SqlServerOutbox<OutboxTestDbContext> CreateOutbox(bool includePayload = false)
            => new(
                provider.GetRequiredService<IServiceScopeFactory>(),
                new SqlServerOutboxOptions { IncludePayloadInValidationErrors = includePayload },
                new RecordingErrorQueue(),
                NullLogger<SqlServerOutbox<OutboxTestDbContext>>.Instance);

        private async Task CommitAsync(IIntegrationEvent integrationEvent)
        {
            await using var unitOfWork = new UnitOfWork<OutboxTestDbContext>(
                provider.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>(),
                CreateOutbox(),
                provider.GetRequiredService<INotificationPublisher>());

            var aggregate = new OutboxTestAggregate();
            aggregate.Raise(integrationEvent);
            _ = unitOfWork.Context.Aggregates.Add(aggregate);
            await unitOfWork.CommitAsync();
        }

        private async Task<(int Aggregates, int Rows)> CountAsync()
        {
            await using var context = await provider.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>().CreateDbContextAsync();
            return (await context.Aggregates.CountAsync(), await context.Outbox.CountAsync());
        }

        /// <summary>An event whose <see cref="Secret"/> has a private setter: written to JSON, but not read back.</summary>
        public sealed class LossyEvent : IIntegrationEvent
        {
            /// <inheritdoc/>
            public Guid Id { get; init; } = Guid.NewGuid();

            /// <inheritdoc/>
            public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;

            /// <summary>A value the serializer writes but cannot set back.</summary>
            public string? Secret { get; private set; }

            /// <summary>Creates the event with <paramref name="secret"/>.</summary>
            public static LossyEvent With(string secret) => new() { Secret = secret };
        }

        /// <summary>An abstract type: the serializer cannot create one when reading back.</summary>
        public abstract class Shape
        {
            /// <summary>How many sides it has.</summary>
            public int Sides { get; init; }
        }

        /// <summary>A concrete <see cref="Shape"/>.</summary>
        public sealed class Square : Shape
        {
        }

        /// <summary>An event with an abstract-typed property.</summary>
        public sealed record ShapeEvent(Shape Shape) : IIntegrationEvent
        {
            /// <inheritdoc/>
            public Guid Id { get; init; } = Guid.NewGuid();

            /// <inheritdoc/>
            public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
        }
    }
}
