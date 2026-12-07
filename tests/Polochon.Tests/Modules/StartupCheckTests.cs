using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Messaging;
using Polochon.Modules;
using Xunit;

namespace Polochon.Tests.Modules
{
    /// <summary>
    /// Tests for the checks <c>AddPolochon</c> and the host's startup run on how modules are
    /// declared and run: a local module needs a self-contained host, a declared module keeps the
    /// queues of its declaration, a facade's inbox is durable where the event bus runs, and a host
    /// without the event bus needs durable outboxes.
    /// </summary>
    public sealed class StartupCheckTests
    {
        /// <summary>A local module in a host without the event bus is rejected when Polochon is added.</summary>
        [Fact(DisplayName = "A local module in a host without the event bus is rejected")]
        public void LocalModuleWithoutEventBusIsRejected()
        {
            var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p => p
                .WithoutEventBus()
                .Host<AlphaModule>()));

            Assert.Contains("AlphaModule is hosted without being declared", exception.Message, StringComparison.Ordinal);
            Assert.Contains("without the event bus", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A local module in a host that also knows facades is rejected when Polochon is added.</summary>
        [Fact(DisplayName = "A local module in a host with facades is rejected")]
        public void LocalModuleBesideAFacadeIsRejected()
        {
            var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p => p
                .Host<AlphaModule>()
                .Declare<BetaModule>(m => m.WithTestDurableInbox(_ => new DurableInbox()))));

            Assert.Contains("AlphaModule is hosted without being declared", exception.Message, StringComparison.Ordinal);
            Assert.Contains("BetaModule is a facade here", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A local module may sit beside declared modules this host runs: the host is self-contained.</summary>
        [Fact(DisplayName = "A local module beside declared and hosted modules starts")]
        public async Task LocalModuleBesideHostedDeclaredModulesStarts()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Host<AlphaModule>()
                .Declare<BetaModule>(m => m.WithTestDurableInbox(_ => new DurableInbox()))
                .Host<BetaModule>());
            await using var provider = services.BuildServiceProvider();

            foreach (var module in provider.GetServices<IModularModule>())
            {
                await module.InitializeAsync();
            }
        }

        /// <summary>
        /// A host callback replacing a queue of a declared module fails its startup, naming the queue:
        /// other processes know the module through its declaration alone.
        /// </summary>
        [Fact(DisplayName = "A queue of a declared module replaced on its host fails at startup")]
        public async Task QueueReplacedOnTheHostOfADeclaredModuleFails()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<AlphaModule>(m => m.WithTestDurableInbox(_ => new DurableInbox()))
                .Host<AlphaModule>(h => h.ConfigureModule((moduleServices, _, _) =>
                {
                    moduleServices.RemoveAll<IOutbox>();
                    _ = moduleServices.AddSingleton<IOutbox, DurableOutbox>();
                })));
            await using var provider = services.BuildServiceProvider();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRequiredService<IModularModule>().InitializeAsync());

            Assert.Contains("Module 'Alpha' is misconfigured", exception.Message, StringComparison.Ordinal);
            Assert.Contains("Host<AlphaModule> registers its IOutbox", exception.Message, StringComparison.Ordinal);
            Assert.Contains("Declare<AlphaModule>", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A host callback leaving the queues alone is fine for a declared module.</summary>
        [Fact(DisplayName = "A host callback leaving a declared module's queues alone starts")]
        public async Task HostCallbackLeavingTheQueuesAloneStarts()
        {
            var marker = new object();
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<AlphaModule>(m => m.WithTestDurableInbox(_ => new DurableInbox()))
                .Host<AlphaModule>(h => h.ConfigureModule((moduleServices, _, _) => moduleServices.AddSingleton(marker))));
            await using var provider = services.BuildServiceProvider();
            var module = (ModuleBase)provider.GetRequiredService<IModularModule>();

            await module.InitializeAsync();

            Assert.Same(marker, module.GetRequiredService<object>());
        }

        /// <summary>A declaration choosing no queue pair leaves the module on the in-memory ones: it starts.</summary>
        [Fact(DisplayName = "A declared module with no inbox nor outbox runs on in-memory queues")]
        public async Task DeclaredModuleWithoutQueuesRunsInMemory()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<AlphaModule>()
                .Host<AlphaModule>());
            await using var provider = services.BuildServiceProvider();
            var module = (ModuleBase)provider.GetRequiredService<IModularModule>();

            await module.InitializeAsync();

            _ = Assert.IsType<MemoryInbox>(module.GetRequiredService<IInbox>());
            _ = Assert.IsType<MemoryOutbox>(module.GetRequiredService<IOutbox>());
            Assert.Null(module.WorkerInbox);
        }

        /// <summary>
        /// In a process running the event bus, a facade with the in-memory inbox fails at startup: the events
        /// delivered to it would stay in this process's memory, where nothing reads them.
        /// </summary>
        [Fact(DisplayName = "A facade with an in-memory inbox fails in a process running the event bus")]
        public async Task FacadeWithAnInMemoryInboxFailsWithTheEventBus()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p.Declare<AlphaModule>());
            await using var provider = services.BuildServiceProvider();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRequiredService<IModularModule>().InitializeAsync());

            Assert.Contains("Module 'Alpha' is misconfigured: it is a facade in this process, which runs the event bus", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>Without the event bus, nothing is delivered to a facade here: its in-memory inbox is fine.</summary>
        [Fact(DisplayName = "A facade with an in-memory inbox starts in a process without the event bus")]
        public async Task FacadeWithAnInMemoryInboxStartsWithoutTheEventBus()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p.WithoutEventBus().Declare<AlphaModule>());
            await using var provider = services.BuildServiceProvider();

            await provider.GetRequiredService<IModularModule>().InitializeAsync();
        }

        /// <summary>A declared module with a durable inbox but the in-memory poison queue fails at startup.</summary>
        /// <param name="hosted">Whether this host runs the module, or only knows it as a facade.</param>
        [Theory(DisplayName = "A declared module with an in-memory poison queue fails at startup")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DeclaredModuleWithAnInMemoryPoisonQueueFails(bool hosted)
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p =>
            {
                _ = p.Declare<AlphaModule>(m => m.WithDurableInbox(_ => new DurableInbox()));
                if (hosted)
                {
                    _ = p.Host<AlphaModule>();
                }
            });
            await using var provider = services.BuildServiceProvider();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRequiredService<IModularModule>().InitializeAsync());

            Assert.Contains("its poison queue is the in-memory one", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A module run by a host without the event bus needs a durable outbox.</summary>
        [Fact(DisplayName = "A module hosted without the event bus and with an in-memory outbox fails at startup")]
        public async Task HostedModuleWithoutEventBusNeedsADurableOutbox()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .WithoutEventBus()
                .Declare<AlphaModule>(m => m.WithTestDurableInbox(_ => new DurableInbox()))
                .Host<AlphaModule>());
            await using var provider = services.BuildServiceProvider();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRequiredService<IModularModule>().InitializeAsync());

            Assert.Contains("Module 'Alpha' is misconfigured", exception.Message, StringComparison.Ordinal);
            Assert.Contains("runs without the event bus", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>With a durable outbox, a module runs in a host without the event bus.</summary>
        [Fact(DisplayName = "A module hosted without the event bus and with a durable outbox starts")]
        public async Task HostedModuleWithoutEventBusAndADurableOutboxStarts()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .WithoutEventBus()
                .Declare<AlphaModule>(m => m
                    .WithTestDurableInbox(_ => new DurableInbox())
                    .ConfigureInfrastructure((moduleServices, _, _) =>
                    {
                        moduleServices.RemoveAll<IOutbox>();
                        _ = moduleServices.AddSingleton<IOutbox, DurableOutbox>();
                    }))
                .Host<AlphaModule>());
            await using var provider = services.BuildServiceProvider();
            var module = (ModuleBase)provider.GetRequiredService<IModularModule>();

            await module.InitializeAsync();

            _ = Assert.IsType<DurableOutbox>(module.GetRequiredService<IOutbox>());
        }

        /// <summary>A facade's outbox is never written in this process: a host without the event bus doesn't check it.</summary>
        [Fact(DisplayName = "A facade in a host without the event bus keeps its in-memory outbox")]
        public async Task FacadeWithoutEventBusKeepsItsInMemoryOutbox()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .WithoutEventBus()
                .Declare<AlphaModule>(m => m.WithTestDurableInbox(_ => new DurableInbox())));
            await using var provider = services.BuildServiceProvider();

            await provider.GetRequiredService<IModularModule>().InitializeAsync();
        }

        private sealed class AlphaModule : ModuleBase
        {
            public AlphaModule()
                : base("Alpha", [])
            {
            }
        }

        private sealed class BetaModule : ModuleBase
        {
            public BetaModule()
                : base("Beta", [])
            {
            }
        }

        /// <summary>Stands for a durable inbox: never read in these tests.</summary>
        private sealed class DurableInbox : IInbox
        {
            public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken)
                => throw new NotSupportedException();

            public MessageValidation Validate(IQueuedMessage message)
                => throw new NotSupportedException();

            public IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync(CancellationToken cancellationToken)
                => throw new NotSupportedException();

            public IAsyncEnumerable<IQueuedMessage> ReadAllMessagesAsync(CancellationToken cancellationToken)
                => throw new NotSupportedException();
        }

        /// <summary>Stands for a durable outbox: never read or written in these tests.</summary>
        private sealed class DurableOutbox : IOutbox
        {
            public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken)
                => throw new NotSupportedException();

            public MessageValidation Validate(IQueuedMessage message)
                => throw new NotSupportedException();

            public IAsyncEnumerable<OutboxMessage> ReadPendingMessagesAsync(CancellationToken cancellationToken)
                => throw new NotSupportedException();

            public ValueTask CompleteAsync(OutboxMessage message, CancellationToken cancellationToken)
                => throw new NotSupportedException();

            public ValueTask RetryLaterAsync(OutboxMessage message, TimeSpan delay, IReadOnlyCollection<string> remainingDestinations, CancellationToken cancellationToken)
                => throw new NotSupportedException();

            public ValueTask DeadLetterAsync(OutboxMessage message, IReadOnlyCollection<string> remainingDestinations, Exception reason, CancellationToken cancellationToken)
                => throw new NotSupportedException();
        }
    }
}
