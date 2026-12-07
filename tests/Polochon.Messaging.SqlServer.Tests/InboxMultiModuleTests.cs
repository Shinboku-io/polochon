using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Modules;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// End to end over SQL Server: a module publishes to its SQL outbox, the event bus relays the event
    /// into another module's SQL inbox, and a drain of that inbox handles it. Skipped unless
    /// <see cref="SqlServerFixture.ConnectionStringVariable"/> is set.
    /// </summary>
    public sealed class InboxMultiModuleTests : IClassFixture<SqlServerFixture>, IAsyncLifetime
    {
        private readonly SqlServerFixture fixture;

        /// <summary>Initializes a new instance of the <see cref="InboxMultiModuleTests"/> class.</summary>
        /// <param name="fixture">The test database.</param>
        public InboxMultiModuleTests(SqlServerFixture fixture)
        {
            this.fixture = fixture;
        }

        /// <inheritdoc/>
        public async ValueTask InitializeAsync()
        {
            fixture.RequireSqlServer();
            _ = await fixture.ExecuteAsync(
                $"DELETE FROM {SqlServerFixture.Table}; DELETE FROM {SqlServerFixture.ErrorTable}; DELETE FROM {SqlServerFixture.InboxTable}; DELETE FROM {SqlServerFixture.PoisonTable};");
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        /// <summary>
        /// The event goes from the source's outbox table to the destination's inbox table, then is
        /// handled by a drain and deleted; the host starts, the two modules' tables being distinct.
        /// </summary>
        [Fact(DisplayName = "The event bus relays a SQL outbox into a SQL inbox, and a drain handles it")]
        public async Task EventBusRelaysIntoASqlInboxThenADrainHandlesIt()
        {
            var contexts = fixture.Services.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>();
            var services = new ServiceCollection();
            _ = services.AddLogging();
            _ = services.AddPolochon(p => p
                .Declare<SourceModule>(m => m
                    .ConfigureInfrastructure((s, _, _) => s.AddSingleton<IPoisonQueue, StandInPoisonQueue>())
                    .WithDurableInbox(_ => new EmptyInbox())
                    .ConfigureInfrastructure((s, _, _) => s.AddSingleton(contexts))
                    .WithSqlServerOutbox<OutboxTestDbContext>())
                .Declare<DestinationModule>(m => m
                    .WithSqlServerInbox<OutboxTestDbContext>()
                    .ConfigureInfrastructure((s, _, _) => s.AddSingleton(contexts)))
                .Host<SourceModule>()
                .Host<DestinationModule>(h => h.WithoutInboxProcessing()));
            await using var provider = services.BuildServiceProvider();
            var lifecycle = provider.GetServices<IHostedService>().Single(x => x.GetType().Name == "LifecycleService");
            await lifecycle.StartAsync(CancellationToken.None);

            var run = Guid.NewGuid().ToString();
            var source = provider.GetServices<IModularModule>().OfType<SourceModule>().Single();
            await source.GetRequiredService<IOutboxWriter>().PublishMessageAsync(new InboxFlowEvent(run), CancellationToken.None);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();
            var delivered = await fixture.ReadInboxRowsAsync();
            var result = await provider.DrainInboxAsync<DestinationModule>();

            Assert.Single(delivered);
            Assert.Equal(1, result.Processed);
            Assert.Null(result.Error);
            Assert.Equal([run], InboxFlowHandler.Handled.Where(x => x == run));
            Assert.Empty(await fixture.ReadInboxRowsAsync());
            Assert.NotNull(Assert.Single(await fixture.ReadRowsAsync()).ProcessedAt);

            await lifecycle.StopAsync(CancellationToken.None);
        }

        /// <summary>An event only the destination handles.</summary>
        /// <param name="Run">Identifies the test run that published it.</param>
        public sealed record InboxFlowEvent(string Run) : IIntegrationEvent
        {
            /// <inheritdoc/>
            public Guid Id { get; init; } = Guid.NewGuid();

            /// <inheritdoc/>
            public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
        }

        /// <summary>Records the runs of the events it handles: found by the destination's scan of this assembly.</summary>
        [SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Found by the module's scan of this assembly.")]
        private sealed class InboxFlowHandler : INotificationHandler<InboxFlowEvent>
        {
            public static ConcurrentQueue<string> Handled { get; } = new();

            public ValueTask Handle(InboxFlowEvent notification, CancellationToken cancellationToken)
            {
                Handled.Enqueue(notification.Run);
                return ValueTask.CompletedTask;
            }
        }

        /// <summary>Publishes events, handles none.</summary>
        [SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Created by AddPolochon, through dependency injection.")]
        private sealed class SourceModule : ModuleBase
        {
            public SourceModule()
                : base("inbox-source", [])
            {
            }
        }

        /// <summary>Handles <see cref="InboxFlowEvent"/> from its SQL Server inbox.</summary>
        [SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Created by AddPolochon, through dependency injection.")]
        private sealed class DestinationModule : ModuleBase
        {
            public DestinationModule()
                : base("inbox-destination", [typeof(DestinationModule).Assembly])
            {
            }
        }

        /// <summary>Stands for the source's durable poison queue: never written here.</summary>
        private sealed class StandInPoisonQueue : IPoisonQueue
        {
            public ValueTask PublishFailedMessageAsync(IQueuedMessage message, Exception exception, CancellationToken cancellationToken)
                => ValueTask.CompletedTask;

            public ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
                => ValueTask.CompletedTask;
        }

        /// <summary>Stands for the source's durable inbox: nothing is delivered to it here.</summary>
        private sealed class EmptyInbox : IInbox
        {
            public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken) => ValueTask.CompletedTask;

            public MessageValidation Validate(IQueuedMessage message) => MessageValidation.Valid;

            public async IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
            {
                await Task.CompletedTask;
                yield break;
            }

            public async IAsyncEnumerable<IQueuedMessage> ReadAllMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
            {
                await Task.CompletedTask;
                yield break;
            }
        }
    }
}
