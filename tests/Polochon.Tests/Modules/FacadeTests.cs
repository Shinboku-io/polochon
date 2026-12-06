using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Messaging;
using Polochon.Modules;
using Polochon.Tests.Domain;
using Xunit;
using TestCommand = Polochon.Tests.Messaging.IntegrationEventToCommandHandlerTests.TestCommand;

namespace Polochon.Tests.Modules
{
    /// <summary>
    /// Tests for facades: a module this process declares (<c>p.Declare&lt;TModule&gt;(...)</c>) but
    /// does not host, only relays integration events to, through its durable inbox.
    /// </summary>
    public sealed class FacadeTests
    {
        /// <summary>
        /// The bus writes an event the facade's module handles to its persistent inbox, then
        /// completes the outbox message; none of the module's handlers or services are built.
        /// </summary>
        [Fact(DisplayName = "An inbox facade receives the events its module handles, without building the module")]
        public async Task RelaysEventsToTheFacadeInbox()
        {
            var inbox = new RecordingInbox();
            await using var provider = await StartAsync(inbox);
            var source = (ModuleBase)Module(provider, "source");

            await source.GetRequiredService<IOutboxWriter>().PublishMessageAsync(new TestIntegrationEvent("relayed"), CancellationToken.None);
            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.Equal(["relayed"], inbox.Received.Select(x => ((TestIntegrationEvent)x).Payload));
            Assert.Equal(0, await source.GetRequiredService<IOutboxMonitor>().CountAsync(CancellationToken.None));
            Assert.True(((ModuleBase)Module(provider, FacadeModule.ModuleName)).IsFacade);
        }

        /// <summary>An event none of the module's handlers handles is not relayed to its facade.</summary>
        [Fact(DisplayName = "An inbox facade does not receive events its module does not handle")]
        public async Task IgnoresEventsTheModuleDoesNotHandle()
        {
            var inbox = new RecordingInbox();
            await using var provider = await StartAsync(inbox);

            Assert.False(Module(provider, FacadeModule.ModuleName).CanHandleIntegrationEvent(new UnhandledEvent()));
            Assert.True(Module(provider, FacadeModule.ModuleName).CanHandleIntegrationEvent(new TestIntegrationEvent("handled")));
        }

        /// <summary>A failed write to the facade's inbox retries the message for that destination only.</summary>
        [Fact(DisplayName = "A failed write to an inbox facade retries the message for that destination only")]
        public async Task RetriesFailedWriteForTheFacadeOnly()
        {
            var inbox = new RecordingInbox { Fails = true };
            await using var provider = await StartAsync(inbox);
            var source = (ModuleBase)Module(provider, "source");

            await source.GetRequiredService<IOutboxWriter>().PublishMessageAsync(new TestIntegrationEvent("retried"), CancellationToken.None);
            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            var pending = Assert.Single((await source.GetRequiredService<IOutboxMonitor>().PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.Equal([FacadeModule.ModuleName], pending.Destinations);
            Assert.Empty(inbox.Received);
        }

        /// <summary>
        /// A facade whose inbox is the in-memory one fails the startup of a host running the event bus,
        /// naming the module: the events delivered there would never be read.
        /// </summary>
        [Fact(DisplayName = "An inbox facade without a durable inbox fails at startup")]
        public async Task FacadeWithoutDurableInboxFailsAtStartup()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p.Declare<FacadeModule>(
                m => m.WithDurableInbox(static _ => new MemoryInbox(new MemoryPoisonQueue(), new MemoryMessagingOptions()))));
            await using var provider = services.BuildServiceProvider();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => provider.GetRequiredService<IModularModule>().InitializeAsync());

            Assert.Contains($"'{FacadeModule.ModuleName}'", exception.Message, StringComparison.Ordinal);
            Assert.Contains("it is a facade in this process, which runs the event bus, but its inbox is the in-memory one", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A command the facade's module handles fails clearly, through the host and the module alike.</summary>
        [Fact(DisplayName = "A command handled by an inbox facade's module fails, naming the facade")]
        public async Task CommandToFacadeFails()
        {
            await using var provider = await StartAsync(new RecordingInbox());
            var command = new TestCommand("not here");

            var routed = await Assert.ThrowsAsync<InvalidOperationException>(
                () => provider.GetRequiredService<IPolochonDispatcher>().SendCommandAsync(command).AsTask());
            var direct = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Module(provider, FacadeModule.ModuleName).SendCommandAsync(command).AsTask());

            Assert.Contains("only declares (a facade)", routed.Message, StringComparison.Ordinal);
            Assert.Contains($"Host<{nameof(FacadeModule)}>", routed.Message, StringComparison.Ordinal);
            Assert.Contains($"'{FacadeModule.ModuleName}'", routed.Message, StringComparison.Ordinal);
            Assert.Equal(routed.Message, direct.Message);
        }

        /// <summary>A facade's persistent inbox is real: its queues can still be administered.</summary>
        [Fact(DisplayName = "An inbox facade's queues can be administered")]
        public async Task FacadeQueuesCanBeAdministered()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p.Declare<FacadeModule>(m => m
                .WithTestDurableInbox(static _ => new MonitoredInbox())
                .WithQueueAdministration<AllowAllPolicy>()));
            await using var provider = services.BuildServiceProvider();
            await provider.GetRequiredService<IModularModule>().InitializeAsync();

            var statistics = await provider.GetRequiredService<IPolochonDispatcher>().SendQueryAsync(new GetQueueStatisticsQuery(FacadeModule.ModuleName));

            Assert.Equal(MonitoredInbox.Count, statistics.Inbox.Count);
        }

        /// <summary>A facade's inbox is processed by the process hosting its module, never this one.</summary>
        [Fact(DisplayName = "An inbox facade rejects inbox processing")]
        public async Task FacadeRejectsInboxProcessing()
        {
            await using var provider = await StartAsync(new RecordingInbox());

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => ((ModuleBase)Module(provider, FacadeModule.ModuleName)).ProcessInboxAsync());

            Assert.Contains($"'{FacadeModule.ModuleName}' is a facade in this process", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>Two module types sharing a name fail the host's startup, naming it.</summary>
        [Fact(DisplayName = "Two modules with the same name fail the host's startup")]
        public async Task DuplicateModuleNamesFailAtStartup()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<SourceModule>(m => m.WithTestDurableInbox(static _ => new RecordingInbox()))
                .Host<SourceModule>()
                .Declare<OtherSourceModule>(m => m.WithTestDurableInbox(static _ => new RecordingInbox())));
            await using var provider = services.BuildServiceProvider();
            var lifecycle = provider.GetServices<IHostedService>().OfType<LifecycleService>().Single();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => lifecycle.StartAsync(CancellationToken.None));

            Assert.Contains("Several modules are named 'source'", exception.Message, StringComparison.Ordinal);
        }

        private static IModularModule Module(IServiceProvider provider, string name)
            => provider.GetServices<IModularModule>().Single(x => x.Name == name);

        private static async Task<ServiceProvider> StartAsync(RecordingInbox inbox)
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<SourceModule>(m => m.WithTestDurableInbox(static _ => new RecordingInbox()))
                .Host<SourceModule>()
                .Declare<FacadeModule>(m => m.WithTestDurableInbox(_ => inbox)));

            var provider = services.BuildServiceProvider();
            foreach (var module in provider.GetServices<IModularModule>())
            {
                await module.InitializeAsync();
            }

            return provider;
        }

        /// <summary>An integration event no handler of this assembly handles.</summary>
        private sealed record UnhandledEvent : IIntegrationEvent
        {
            public Guid Id { get; init; } = Guid.NewGuid();

            public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
        }

        /// <summary>Stands in for a persistent inbox: records what it is given, or fails every write.</summary>
        private sealed class RecordingInbox : IInbox
        {
            public bool Fails { get; init; }

            public List<IQueuedMessage> Received { get; } = [];

            public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken)
            {
                if (Fails)
                {
                    throw new InvalidOperationException("Inbox unavailable (test).");
                }

                Received.Add(message);
                return ValueTask.CompletedTask;
            }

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

        /// <summary>A persistent inbox that can be monitored, reporting a fixed count.</summary>
        private sealed class MonitoredInbox : IInbox, IInboxMonitor
        {
            public const long Count = 7;

            private readonly RecordingInbox inner = new();

            public QueueMonitorCapabilities Capabilities => QueueMonitorCapabilities.None;

            public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken) => inner.PublishMessageAsync(message, cancellationToken);

            public MessageValidation Validate(IQueuedMessage message) => inner.Validate(message);

            public IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync(CancellationToken cancellationToken) => inner.ReceiveMessagesAsync(cancellationToken);

            public IAsyncEnumerable<IQueuedMessage> ReadAllMessagesAsync(CancellationToken cancellationToken) => inner.ReadAllMessagesAsync(cancellationToken);

            public ValueTask<long> CountAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Count);

            public ValueTask<MessagePage> PeekAsync(string? cursor, int pageSize, CancellationToken cancellationToken)
                => ValueTask.FromResult(new MessagePage([], null));

            public ValueTask<bool> AbandonAsync(string messageId, string reason, CancellationToken cancellationToken) => ValueTask.FromResult(false);
        }

        private sealed class AllowAllPolicy : IQueueAdministrationPolicy
        {
            public ValueTask<IReadOnlyList<ValidationError>> ValidateAsync(IQueueAdministrationRequest request, CancellationToken cancellationToken)
                => ValueTask.FromResult<IReadOnlyList<ValidationError>>([]);
        }

        private sealed class SourceModule : ModuleBase
        {
            public SourceModule()
                : base("source", [])
            {
            }
        }

        /// <summary>Another module type, named like <see cref="SourceModule"/>.</summary>
        private sealed class OtherSourceModule : ModuleBase
        {
            public OtherSourceModule()
                : base("source", [])
            {
            }
        }

        /// <summary>
        /// Scans this assembly, whose handlers handle <see cref="TestIntegrationEvent"/> and
        /// <see cref="TestCommand"/>, but fails if its services or initialization ever run.
        /// </summary>
        private sealed class FacadeModule : ModuleBase
        {
            public const string ModuleName = "facade";

            public FacadeModule()
                : base(ModuleName, [typeof(FacadeTests).Assembly])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
                => throw new InvalidOperationException("A facade's services must not be registered.");

            protected override Task OnInitializedAsync()
                => throw new InvalidOperationException("A facade must not be initialized as a hosted module.");
        }
    }
}
