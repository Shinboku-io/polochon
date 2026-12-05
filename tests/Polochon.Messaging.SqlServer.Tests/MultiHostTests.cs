using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Modules;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Several hosts sharing one SQL Server outbox, each built from the same declarations: a web
    /// host runs a module without the event bus, and an event bus host, where every module is a
    /// facade, relays that module's outbox and settles its rows. Skipped unless
    /// <see cref="SqlServerFixture.ConnectionStringVariable"/> is set.
    /// </summary>
    public sealed class MultiHostTests : IClassFixture<SqlServerFixture>, IAsyncLifetime
    {
        private readonly SqlServerFixture fixture;
        private readonly RecordingInbox sourceInbox = new();
        private readonly RecordingInbox destinationInbox = new();

        /// <summary>Initializes a new instance of the <see cref="MultiHostTests"/> class.</summary>
        /// <param name="fixture">The test database.</param>
        public MultiHostTests(SqlServerFixture fixture)
        {
            this.fixture = fixture;
        }

        /// <inheritdoc/>
        public async ValueTask InitializeAsync()
        {
            fixture.RequireSqlServer();
            _ = await fixture.ExecuteAsync($"DELETE FROM {SqlServerFixture.Table}; DELETE FROM {SqlServerFixture.ErrorTable};");
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        /// <summary>
        /// The web host writes an event to its module's SQL outbox; the event bus host, which only
        /// knows facades, reads that outbox, delivers the event to the destination's inbox and
        /// completes the row.
        /// </summary>
        [Fact(DisplayName = "An event bus host of facades relays and settles another host's SQL outbox")]
        public async Task EventBusHostOfFacadesRelaysAnotherHostsOutbox()
        {
            await using var web = await StartAsync(p => Declarations(p).WithoutEventBus().Host<SourceModule>());
            await using var bus = await StartAsync(p => Declarations(p));

            var source = Module<SourceModule>(web);
            await source.GetRequiredService<IOutboxWriter>().PublishMessageAsync(new OutboxTestEvent("relayed"), CancellationToken.None);

            await bus.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.True(Module<SourceModule>(bus).IsFacade);
            Assert.Equal(["relayed"], destinationInbox.Received.Select(x => ((OutboxTestEvent)x).Payload));

            // Settled: completed rows are kept for the outbox's retention, marked processed and unleased.
            var row = Assert.Single(await fixture.ReadRowsAsync());
            Assert.NotNull(row.ProcessedAt);
            Assert.Null(row.LeaseId);
        }

        /// <summary>
        /// A drain in a host without the event bus handles the inbox but relays nothing: the rows
        /// its module published stay in the outbox for the event bus host.
        /// </summary>
        [Fact(DisplayName = "A drain in a host without the event bus leaves the outbox to the event bus host")]
        public async Task DrainWithoutEventBusDoesNotRelay()
        {
            await using var web = await StartAsync(p => Declarations(p).WithoutEventBus().Host<SourceModule>());
            var source = Module<SourceModule>(web);
            await source.GetRequiredService<IOutboxWriter>().PublishMessageAsync(new OutboxTestEvent("pending"), CancellationToken.None);

            var result = await web.DrainInboxAsync<SourceModule>();

            Assert.Equal(new InboxDrainResult(0, 0), result);
            Assert.Null(web.GetService<EventBus>());
            Assert.Empty(destinationInbox.Received);
            Assert.Null(Assert.Single(await fixture.ReadRowsAsync()).ProcessedAt);
        }

        /// <summary>
        /// A row still owed to a module the relaying host does not know (#39) stays in the outbox,
        /// owed to that module, instead of being completed.
        /// </summary>
        [Fact(DisplayName = "A row owed to a module the relaying host does not know stays pending for it")]
        public async Task RowOwedToAnUnknownModuleStaysPending()
        {
            // A first relay delivered to "destination", then failed for "unknown": the row is retried for "unknown" only.
            var outbox = fixture.CreateOutbox(new SqlServerOutboxOptions());
            await outbox.PublishMessageAsync(new OutboxTestEvent("owed"), CancellationToken.None);
            await RetryForAsync(outbox, "unknown");
            var attempts = Assert.Single(await fixture.ReadRowsAsync()).Attempts;

            await using var bus = await StartAsync(p => Declarations(p));
            await bus.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            var row = Assert.Single(await fixture.ReadRowsAsync());
            Assert.Null(row.ProcessedAt);
            Assert.Equal(attempts + 1, row.Attempts); // the bus read the row, and kept it
            Assert.Contains("\"unknown\"", row.Destinations, StringComparison.Ordinal);
            Assert.DoesNotContain(DestinationModule.ModuleName, row.Destinations, StringComparison.Ordinal);
            Assert.Empty(destinationInbox.Received);
        }

        private static TModule Module<TModule>(IServiceProvider services)
            where TModule : ModuleBase
            => services.GetServices<IModularModule>().OfType<TModule>().Single();

        private static async Task RetryForAsync(SqlServerOutbox<OutboxTestDbContext> outbox, string destination)
        {
            await foreach (var pending in outbox.ReadPendingMessagesAsync(CancellationToken.None))
            {
                await outbox.RetryLaterAsync(pending, TimeSpan.Zero, [destination], CancellationToken.None);
                return;
            }

            Assert.Fail("The outbox row was not read back.");
        }

        private static async Task<ServiceProvider> StartAsync(Action<PolochonBuilder> configure)
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(configure);
            var provider = services.BuildServiceProvider();
            foreach (var module in provider.GetServices<IModularModule>())
            {
                await module.InitializeAsync();
            }

            return provider;
        }

        /// <summary>
        /// The declarations every host applies, as an application would share them: both modules
        /// keep their outbox in the shared database, each with its durable inbox and poison queue.
        /// </summary>
        private PolochonBuilder Declarations(PolochonBuilder p)
            => p
                .Declare<SourceModule>(m => Database(DurableInbox(m, sourceInbox))
                    .WithSqlServerOutbox<OutboxTestDbContext>())
                .Declare<DestinationModule>(m => Database(DurableInbox(m, destinationInbox))
                    .WithSqlServerOutbox<OutboxTestDbContext>());

        // An inbox and its poison queue are a pair: the stand-in inbox gets a stand-in poison queue.
        private static IDurableModuleDeclaration DurableInbox(IModuleInboxChoice declaration, RecordingInbox inbox)
            => declaration
                .ConfigureInfrastructure((services, _, _) => services.AddSingleton<IPoisonQueue, StandInPoisonQueue>())
                .WithDurableInbox(_ => inbox);

        private IDurableModuleDeclaration Database(IDurableModuleDeclaration declaration)
        {
            var contexts = fixture.Services.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>();
            return declaration.ConfigureInfrastructure((services, _, _) => services.AddSingleton(contexts));
        }

        /// <summary>Publishes events, handles none.</summary>
        [SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Created by AddPolochon, through dependency injection.")]
        private sealed class SourceModule : ModuleBase
        {
            public SourceModule()
                : base("source", [])
            {
            }
        }

        /// <summary>Handles <see cref="OutboxTestEvent"/> (see <see cref="DestinationHandler"/>); only ever a facade here.</summary>
        [SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Created by AddPolochon, through dependency injection.")]
        private sealed class DestinationModule : ModuleBase
        {
            public const string ModuleName = "destination";

            public DestinationModule()
                : base(ModuleName, [typeof(DestinationModule).Assembly])
            {
            }
        }

        /// <summary>Makes <see cref="DestinationModule"/> handle <see cref="OutboxTestEvent"/>: found by its facade's scan, never built.</summary>
        [SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Found by the facade's scan of the module's assembly.")]
        private sealed class DestinationHandler : INotificationHandler<OutboxTestEvent>
        {
            public ValueTask Handle(OutboxTestEvent notification, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        }

        /// <summary>Stands for a durable poison queue: these tests never dead-letter.</summary>
        private sealed class StandInPoisonQueue : IPoisonQueue
        {
            public ValueTask PublishFailedMessageAsync(IIntegrationEvent message, Exception exception, CancellationToken cancellationToken)
                => ValueTask.CompletedTask;

            public ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
                => ValueTask.CompletedTask;
        }

        /// <summary>Stands for a durable inbox: records what it is given, and is read empty.</summary>
        private sealed class RecordingInbox : IInbox
        {
            private readonly List<IIntegrationEvent> received = [];

            public IReadOnlyList<IIntegrationEvent> Received
            {
                get
                {
                    lock (received)
                    {
                        return [.. received];
                    }
                }
            }

            public ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
            {
                lock (received)
                {
                    received.Add(message);
                }

                return ValueTask.CompletedTask;
            }

            public MessageValidation Validate(IIntegrationEvent message) => MessageValidation.Valid;

            public async IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
            {
                await Task.CompletedTask;
                yield break;
            }

            public async IAsyncEnumerable<IIntegrationEvent> ReadAllMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
            {
                await Task.CompletedTask;
                yield break;
            }
        }
    }
}
