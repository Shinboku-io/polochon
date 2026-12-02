using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Mediation;
using Polochon.Persistence;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Tests for <see cref="SqlServerOutboxOptions.VerifyRoundTrip"/>: an integration event that
    /// would not be read back unchanged makes the commit fail, so neither it nor the changes that
    /// raised it are saved.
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

        /// <summary>An event that round-trips cleanly is saved as usual.</summary>
        [Fact]
        public async Task EventThatRoundTrips_IsSaved()
        {
            var (aggregates, rows) = await CommitAsync(new OutboxTestEvent("fine"), verifyRoundTrip: true);

            Assert.Equal(1, aggregates);
            Assert.Equal(1, rows);
        }

        /// <summary>
        /// A value lost when read back (here, a property with a private setter) fails the commit,
        /// naming the property's path but not its value.
        /// </summary>
        [Fact]
        public async Task EventLosingAValue_FailsTheCommit_AndSavesNothing()
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => CommitAsync(LossyEvent.With(Secret), verifyRoundTrip: true));

            Assert.Contains(nameof(LossyEvent), exception.Message, StringComparison.Ordinal);
            Assert.Contains("$.Secret", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Secret, exception.Message, StringComparison.Ordinal);
            Assert.Equal((0, 0), await CountAsync());
        }

        /// <summary>An event that cannot be read back at all (an abstract-typed property) fails the commit.</summary>
        [Fact]
        public async Task EventThatCannotBeReadBack_FailsTheCommit_AndSavesNothing()
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => CommitAsync(new ShapeEvent(new Square { Sides = 4 }), verifyRoundTrip: true));

            Assert.Contains(nameof(ShapeEvent), exception.Message, StringComparison.Ordinal);
            Assert.Contains("cannot be read back", exception.Message, StringComparison.Ordinal);
            Assert.NotNull(exception.InnerException);
            Assert.Equal((0, 0), await CountAsync());
        }

        /// <summary>Directly published events are checked too, before anything is stored.</summary>
        [Fact]
        public async Task PublishMessageAsync_ChecksTheRoundTripToo()
        {
            var outbox = CreateOutbox(verifyRoundTrip: true);

            _ = await Assert.ThrowsAsync<InvalidOperationException>(
                () => outbox.PublishMessageAsync(LossyEvent.With(Secret), CancellationToken.None).AsTask());

            await using var context = await provider.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>().CreateDbContextAsync();
            Assert.Empty(await context.Outbox.ToListAsync());
        }

        /// <summary>With the check turned off, a lossy event is saved as is.</summary>
        [Fact]
        public async Task WithVerificationOff_ALossyEventIsSaved()
        {
            var (aggregates, rows) = await CommitAsync(LossyEvent.With(Secret), verifyRoundTrip: false);

            Assert.Equal(1, aggregates);
            Assert.Equal(1, rows);
        }

        /// <summary>The check is on by default.</summary>
        [Fact]
        public void VerifyRoundTrip_IsOnByDefault() => Assert.True(new SqlServerOutboxOptions().VerifyRoundTrip);

        private SqlServerOutbox<OutboxTestDbContext> CreateOutbox(bool verifyRoundTrip)
            => new(
                provider.GetRequiredService<IServiceScopeFactory>(),
                new SqlServerOutboxOptions { VerifyRoundTrip = verifyRoundTrip },
                new RecordingErrorQueue(),
                NullLogger<SqlServerOutbox<OutboxTestDbContext>>.Instance);

        private async Task<(int Aggregates, int Rows)> CommitAsync(IIntegrationEvent integrationEvent, bool verifyRoundTrip)
        {
            var outbox = CreateOutbox(verifyRoundTrip);

            await using (var unitOfWork = new UnitOfWork<OutboxTestDbContext>(
                provider.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>(),
                outbox,
                provider.GetRequiredService<INotificationPublisher>()))
            {
                var aggregate = new OutboxTestAggregate();
                aggregate.Raise(integrationEvent);
                _ = unitOfWork.Context.Aggregates.Add(aggregate);
                await unitOfWork.CommitAsync();
            }

            return await CountAsync();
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
