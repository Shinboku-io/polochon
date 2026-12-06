using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Messaging;
using Polochon.Modules;
using Polochon.Tests.Workers;
using Xunit;

namespace Polochon.Tests.Modules
{
    /// <summary>
    /// Tests for how a module runs as a Worker (<c>p.Worker&lt;TModule&gt;()</c>), and for its worker inbox
    /// pair (<c>m.WithWorker(...)</c>): the registration rules, the keyed worker queues, and what a Worker
    /// registers that a Host does not.
    /// </summary>
    public sealed class WorkerRegistrationTests
    {
        /// <summary>One process never runs a module both as a Host and as a Worker, whatever the order.</summary>
        /// <param name="hostFirst">Whether <c>Host</c> is called before <c>Worker</c>.</param>
        [Theory(DisplayName = "Host and Worker of the same module in one process throws")]
        [InlineData(true)]
        [InlineData(false)]
        public void HostAndWorkerOfTheSameModuleThrows(bool hostFirst)
        {
            var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p =>
            {
                _ = Declare(p);
                _ = hostFirst ? p.Host<WorkerModule>().Worker<WorkerModule>() : p.Worker<WorkerModule>().Host<WorkerModule>();
            }));

            Assert.Contains("WorkerModule cannot run both as a Host and as a Worker in one process", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A module runs as a Worker once.</summary>
        [Fact(DisplayName = "A module registered twice as a Worker throws")]
        public void WorkerTwiceThrows()
        {
            var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p => Declare(p)
                .Worker<WorkerModule>()
                .Worker<WorkerModule>()));

            Assert.Contains("WorkerModule already runs as a Worker", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A Worker processes a worker inbox, which its module must declare.</summary>
        /// <param name="declared">Whether the module is declared, without a worker inbox, or not declared at all.</param>
        [Theory(DisplayName = "A Worker without a declared worker inbox throws")]
        [InlineData(true)]
        [InlineData(false)]
        public void WorkerWithoutWorkerInboxThrows(bool declared)
        {
            var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p =>
            {
                if (declared)
                {
                    _ = p.Declare<WorkerModule>(m => m.WithTestDurableInbox());
                }

                _ = p.Worker<WorkerModule>();
            }));

            Assert.Contains("WorkerModule runs as a Worker, but it is not declared with a worker inbox", exception.Message, StringComparison.Ordinal);
            Assert.Contains("WithWorker", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A worker inbox is declared once.</summary>
        [Fact(DisplayName = "WithWorker twice throws")]
        public void WithWorkerTwiceThrows()
        {
            var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p => p
                .Declare<WorkerModule>(m => m
                    .WithWorker(w => w.WithTestDurableInbox())
                    .WithWorker(w => w.WithTestDurableInbox()))));

            Assert.Contains("call WithWorker once", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>The worker declaration's callbacks are required, and it knows its module.</summary>
        [Fact(DisplayName = "The worker declaration rejects null callbacks and knows its module")]
        public void WorkerDeclarationRejectsNullCallbacks()
        {
            var types = new List<Type>();
            _ = Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddPolochon(p => p.Declare<WorkerModule>(m => m.WithWorker(null!))));
            _ = Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddPolochon(p => p.Declare<WorkerModule>(m => m.WithWorker(w => w.WithDurableInbox(null!)))));
            _ = Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddPolochon(p => p.Declare<WorkerModule>(m => m.WithWorker(w => w.ConfigureInfrastructure(null!).WithTestDurableInbox()))));
            _ = new ServiceCollection().AddPolochon(p => p.Declare<WorkerModule>(m => m.WithWorker(w =>
            {
                types.Add(w.ModuleType);
                var durable = w.WithTestDurableInbox();
                types.Add(durable.ModuleType);
                Assert.Same(durable, durable.ConfigureInfrastructure((_, _, _) => { }));
                return durable;
            })));

            Assert.Equal([typeof(WorkerModule), typeof(WorkerModule)], types);
        }

        /// <summary>
        /// A local module (hosted, not declared) has no worker inbox: one with worker message handlers fails
        /// when the host creates it, saying to declare it with a worker inbox and run a Worker.
        /// </summary>
        [Fact(DisplayName = "A local module with worker message handlers fails at startup")]
        public async Task LocalModuleWithWorkerHandlersFails()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p.Host<WorkerModule>());
            await using var provider = services.BuildServiceProvider();

            var exception = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IModularModule>());

            Assert.Contains("has worker message handlers, but it is hosted without being declared", exception.Message, StringComparison.Ordinal);
            Assert.Contains("Worker<WorkerModule>", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>
        /// The worker inbox pair is registered as keyed services of the usual contracts, the monitors and
        /// the reader and writer being the queues themselves.
        /// </summary>
        [Fact(DisplayName = "The worker inbox pair is registered as keyed services")]
        public async Task WorkerPairIsRegisteredAsKeyedServices()
        {
            await using var provider = await StartAsync(p => Declare(p).Host<WorkerModule>(h => h.WithoutInboxProcessing()));
            var module = Module(provider);

            var inbox = Assert.IsType<TestDurableInbox>(module.ServiceProvider.GetRequiredKeyedService<IInbox>(PolochonQueueKeys.Worker));
            Assert.Same(inbox, module.ServiceProvider.GetRequiredKeyedService<IInboxWriter>(PolochonQueueKeys.Worker));
            Assert.Same(inbox, module.ServiceProvider.GetRequiredKeyedService<IInboxReader>(PolochonQueueKeys.Worker));
            Assert.Same(inbox, module.ServiceProvider.GetRequiredKeyedService<IInboxMonitor>(PolochonQueueKeys.Worker));
            var poison = Assert.IsType<TestDurablePoisonQueue>(module.ServiceProvider.GetRequiredKeyedService<IPoisonQueue>(PolochonQueueKeys.Worker));
            Assert.Same(poison, module.ServiceProvider.GetRequiredKeyedService<IPoisonQueueMonitor>(PolochonQueueKeys.Worker));

            // Not the module's inbox pair.
            Assert.NotSame(inbox, module.GetRequiredService<IInbox>());
            Assert.NotSame(poison, module.GetRequiredService<IPoisonQueue>());
            Assert.NotNull(module.WorkerInbox);
        }

        /// <summary>A module declared without a worker inbox has no worker queue, and handles no worker message.</summary>
        [Fact(DisplayName = "A module without a worker inbox has no worker queue")]
        public async Task ModuleWithoutWorkerInboxHasNoWorkerQueue()
        {
            await using var provider = await StartAsync(p => p.Declare<WorkerModule>(m => m.WithTestDurableInbox()).Host<WorkerModule>());
            var module = Module(provider);

            Assert.Null(module.WorkerInbox);
            Assert.Null(module.ServiceProvider.GetKeyedService<IInbox>(PolochonQueueKeys.Worker));
            Assert.False(module.CanHandleWorkerMessage(new DoWork("x")));
        }

        /// <summary>
        /// A module handles a worker message when it declares a worker inbox and a handler for its type, read
        /// from its assemblies, so a Host, which does not register the handlers, knows it too.
        /// </summary>
        [Fact(DisplayName = "CanHandleWorkerMessage reads the handled types in every mode")]
        public async Task CanHandleWorkerMessageReadsTheHandledTypes()
        {
            await using var provider = await StartAsync(p => Declare(p).Host<WorkerModule>(h => h.WithoutInboxProcessing()));
            var module = Module(provider);

            Assert.True(module.CanHandleWorkerMessage(new DoWork("x")));
            Assert.False(module.CanHandleWorkerMessage(new UnhandledWork()));
            _ = Assert.Throws<ArgumentNullException>(() => module.CanHandleWorkerMessage(null!));
        }

        /// <summary>
        /// A Host never runs <c>ConfigureWorkerServices</c> nor registers the worker message handlers, so a
        /// handler depending on a worker-only service is never built there; a Worker registers both.
        /// </summary>
        [Fact(DisplayName = "Worker services and handlers are registered only in Worker mode")]
        public async Task WorkerServicesOnlyInWorkerMode()
        {
            await using var hostProvider = await StartAsync(p => Declare(p).Host<WorkerModule>(h => h.WithoutInboxProcessing()), validate: true);
            await using var workerProvider = await StartAsync(p => Declare(p).Worker<WorkerModule>(), validate: true);
            var host = Module(hostProvider);
            var worker = Module(workerProvider);

            Assert.False(host.IsWorker);
            Assert.Null(host.GetService<WorkLog>());
            Assert.Null(host.ServiceProvider.GetService<IWorkerMessageHandler<DoWork>>());

            Assert.True(worker.IsWorker);
            Assert.False(worker.IsFacade);
            Assert.NotNull(worker.GetService<WorkLog>());
            _ = Assert.IsType<DoWorkHandler>(worker.ServiceProvider.CreateScope().ServiceProvider.GetRequiredService<IWorkerMessageHandler<DoWork>>());
        }

        /// <summary>A Worker module is built fully: its commands and queries are registered.</summary>
        [Fact(DisplayName = "A Worker module handles its queries")]
        public async Task WorkerModuleHandlesItsQueries()
        {
            await using var provider = await StartAsync(p => Declare(p).Worker<WorkerModule>());

            Assert.Equal("echo", await Module(provider).SendQueryAsync(new EchoQuery("echo")));
        }

        /// <summary>Different modules may run in different ways in one process.</summary>
        [Fact(DisplayName = "Different modules in different modes in one process start")]
        public async Task DifferentModulesInDifferentModesStart()
        {
            await using var provider = await StartAsync(p => Declare(p)
                .Worker<WorkerModule>()
                .Declare<SecondWorkerModule>(m => m.WithTestDurableInbox().WithWorker(w => w.WithTestDurableInbox()))
                .Host<SecondWorkerModule>(h => h.WithoutInboxProcessing()));

            var modules = provider.GetServices<IModularModule>().OfType<ModuleBase>().ToList();
            Assert.True(modules.OfType<WorkerModule>().Single(x => x is not SecondWorkerModule).IsWorker);
            Assert.False(modules.OfType<SecondWorkerModule>().Single().IsWorker);
        }

        /// <summary>A Worker gets no message pump unless its continuous processing is turned on.</summary>
        [Fact(DisplayName = "A Worker gets a message pump only with continuous processing")]
        public void WorkerGetsAPumpOnlyWhenContinuous()
        {
            var drained = new ServiceCollection().AddLogging();
            _ = drained.AddPolochon(p => Declare(p).Worker<WorkerModule>());
            var continuous = new ServiceCollection().AddLogging();
            _ = continuous.AddPolochon(p => Declare(p).Worker<WorkerModule>(w => w.WithContinuousProcessing()));

            using var drainedProvider = drained.BuildServiceProvider();
            using var continuousProvider = continuous.BuildServiceProvider();

            Assert.Empty(drainedProvider.GetServices<IHostedService>().OfType<InboxProcessor>());
            _ = Assert.Single(continuousProvider.GetServices<IHostedService>().OfType<InboxProcessor>());
        }

        /// <summary>The Worker builder's methods return the builder, and continuous processing is set once.</summary>
        [Fact(DisplayName = "Every Worker builder method returns its builder")]
        public void WorkerBuilderReturnsItself()
        {
            _ = new ServiceCollection().AddPolochon(p => Declare(p).Worker<WorkerModule>(w =>
            {
                Assert.Equal(typeof(WorkerModule), w.ModuleType);
                Assert.Same(w, w.Configure((_, _, _) => { }));
                Assert.Same(w, w.ConfigureModule((_, _, _) => { }));
                Assert.Same(w, w.ConfigureHostServices(_ => { }));
                Assert.Same(w, w.WithOptions(new WorkerSettings()));
                Assert.Same(w, w.WithQueueAdministration<AllowAll>());
                Assert.Same(w, w.WithContinuousProcessing(new InboxProcessingOptions { Clock = TimeSpan.FromSeconds(2) }));
            }));

            var twice = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p => Declare(p)
                .Worker<WorkerModule>(w => w.WithContinuousProcessing().WithContinuousProcessing())));
            Assert.Contains("call WithContinuousProcessing once", twice.Message, StringComparison.Ordinal);
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddPolochon(p => Declare(p)
                .Worker<WorkerModule>(w => w.WithContinuousProcessing(new InboxProcessingOptions { Clock = TimeSpan.Zero }))));
            _ = Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddPolochon(p => Declare(p).Worker<WorkerModule>(w => w.ConfigureModule(null!))));
        }

        /// <summary>The settings given to <c>WithOptions</c> reach the Worker module's container.</summary>
        [Fact(DisplayName = "WithOptions on a Worker registers its settings in the module")]
        public async Task WithOptionsOnAWorkerRegistersTheSettings()
        {
            var settings = new WorkerSettings();
            await using var provider = await StartAsync(p => Declare(p).Worker<WorkerModule>(w => w.WithOptions(settings)));

            Assert.Same(settings, Module(provider).GetRequiredService<WorkerSettings>());
        }

        /// <summary>A Worker's callbacks must leave the declared queues alone, like a Host's.</summary>
        [Fact(DisplayName = "A queue of a declared module replaced by its Worker fails at startup")]
        public async Task QueueReplacedByTheWorkerFails()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => Declare(p).Worker<WorkerModule>(w => w.ConfigureModule((moduleServices, _, _) =>
            {
                moduleServices.RemoveAllKeyed<IInbox>(PolochonQueueKeys.Worker);
                _ = moduleServices.AddKeyedSingleton<IInbox>(PolochonQueueKeys.Worker, (sp, _) => new TestDurableInbox(sp.GetRequiredKeyedService<IPoisonQueue>(PolochonQueueKeys.Worker)));
            })));
            await using var provider = services.BuildServiceProvider();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRequiredService<IModularModule>().InitializeAsync());

            Assert.Contains("Worker<WorkerModule> registers its IInbox", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A worker inbox that is in fact the in-memory one fails at startup: the pair is always durable.</summary>
        [Fact(DisplayName = "An in-memory worker inbox fails at startup")]
        public async Task InMemoryWorkerInboxFails()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<WorkerModule>(m => m.WithTestDurableInbox().WithWorker(w => w
                    .ConfigureInfrastructure((s, _, _) => s.AddKeyedSingleton<IPoisonQueue, TestDurablePoisonQueue>(PolochonQueueKeys.Worker))
                    .WithDurableInbox(sp => new MemoryInbox(sp.GetRequiredKeyedService<IPoisonQueue>(PolochonQueueKeys.Worker), new MemoryMessagingOptions()))))
                .Worker<WorkerModule>());
            await using var provider = services.BuildServiceProvider();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRequiredService<IModularModule>().InitializeAsync());

            Assert.Contains("its worker inbox is missing or the in-memory one", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A durable worker inbox left with the in-memory worker poison queue fails at startup.</summary>
        /// <param name="facade">Whether this process only knows the module, as a facade.</param>
        [Theory(DisplayName = "An in-memory worker poison queue fails at startup")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task InMemoryWorkerPoisonQueueFails(bool facade)
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p =>
            {
                _ = p.Declare<WorkerModule>(m => m.WithTestDurableInbox().WithWorker(w => w.WithDurableInbox(_ => new TestDurableInbox(new TestDurablePoisonQueue()))));
                if (!facade)
                {
                    _ = p.Worker<WorkerModule>();
                }
            });
            await using var provider = services.BuildServiceProvider();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRequiredService<IModularModule>().InitializeAsync());

            Assert.Contains("the worker inbox's poison queue is the in-memory one", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A Worker in a process without the event bus needs a durable outbox, like a Host.</summary>
        [Fact(DisplayName = "A Worker without the event bus and with an in-memory outbox fails at startup")]
        public async Task WorkerWithoutEventBusNeedsADurableOutbox()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => Declare(p).WithoutEventBus().Worker<WorkerModule>());
            await using var provider = services.BuildServiceProvider();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRequiredService<IModularModule>().InitializeAsync());

            Assert.Contains("runs without the event bus", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>
        /// A Worker does not read its module's inbox: in a process running the event bus, an in-memory inbox
        /// fails at startup, since the events delivered there would never be read.
        /// </summary>
        [Fact(DisplayName = "A Worker with an in-memory inbox fails in a process running the event bus")]
        public async Task WorkerWithAnInMemoryInboxFailsWithTheEventBus()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<WorkerModule>(m => m.WithWorker(w => w.WithTestDurableInbox()))
                .Worker<WorkerModule>());
            await using var provider = services.BuildServiceProvider();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRequiredService<IModularModule>().InitializeAsync());

            Assert.Contains("it is run as a Worker in this process, which runs the event bus, but its inbox is the in-memory one", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>The worker inbox pair reports its locations as the module's worker queues.</summary>
        [Fact(DisplayName = "A worker inbox sharing the inbox's queue fails at startup")]
        public async Task WorkerInboxSharingTheInboxQueueFails()
        {
            var services = new ServiceCollection().AddLogging();
            _ = services.AddPolochon(p => p
                .Declare<WorkerModule>(m => m
                    .WithTestDurableInbox()
                    .ConfigureInfrastructure((s, _, _) => s.AddSingleton(new QueueLocation(ModuleQueue.Inbox, "Test", "account/shared")))
                    .WithWorker(w => w
                        .ConfigureInfrastructure((s, _, _) => s.AddSingleton(new QueueLocation(ModuleQueue.WorkerInbox, "Test", "account/shared")))
                        .WithTestDurableInbox()))
                .Host<WorkerModule>(h => h.WithoutInboxProcessing()));
            await using var provider = services.BuildServiceProvider();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetServices<IHostedService>().OfType<LifecycleService>().Single().StartAsync(CancellationToken.None));

            Assert.Contains("module 'worker-module' (Inbox)", exception.Message, StringComparison.Ordinal);
            Assert.Contains("module 'worker-module' (WorkerInbox)", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>The host logs how it runs each module, Workers and facades included, and their queues.</summary>
        [Fact(DisplayName = "The host logs each Worker's and facade's mode")]
        public async Task StartupLogsWorkersAndFacades()
        {
            var services = new ServiceCollection().AddFakeLogging();
            _ = services.AddPolochon(p => Declare(p)
                .Worker<WorkerModule>(w => w.WithContinuousProcessing())
                .Declare<SecondWorkerModule>(m => m.WithTestDurableInbox()));
            await using var provider = services.BuildServiceProvider();
            await provider.GetServices<IHostedService>().OfType<LifecycleService>().Single().StartAsync(CancellationToken.None);

            var lines = provider.GetFakeLogCollector().GetSnapshot().Select(record => record.Message).Where(x => x.StartsWith("Module ", StringComparison.Ordinal)).ToList();

            Assert.Equal(
                [
                    $"Module {WorkerModule.ModuleName}: Worker (worker inbox processed continuously); outbox memory, relayed here; inbox TestDurableInbox (poison TestDurablePoisonQueue); worker inbox TestDurableInbox (poison TestDurablePoisonQueue)",
                    $"Module {SecondWorkerModule.Name2}: facade; outbox memory, relayed here; inbox TestDurableInbox (poison TestDurablePoisonQueue)",
                ],
                lines);
        }

        /// <summary>Declares <see cref="WorkerModule"/> with an inbox and a worker inbox standing for durable ones.</summary>
        internal static PolochonBuilder Declare(PolochonBuilder p)
            => p.Declare<WorkerModule>(m => m.WithTestDurableInbox().WithWorker(w => w.WithTestDurableInbox()));

        private static WorkerModule Module(IServiceProvider provider)
            => provider.GetServices<IModularModule>().OfType<WorkerModule>().First(x => x is not SecondWorkerModule);

        private static async Task<ServiceProvider> StartAsync(Action<PolochonBuilder> configure, bool validate = false)
        {
            var services = new ServiceCollection().AddLogging();
            _ = services.AddPolochon(configure);
            var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = validate, ValidateScopes = validate });
            await provider.GetServices<IHostedService>().OfType<LifecycleService>().Single().StartAsync(CancellationToken.None);
            return provider;
        }

        /// <summary>A worker message no handler handles.</summary>
        private sealed record UnhandledWork : IWorkerMessage;

        /// <summary>Settings handed to a Worker.</summary>
        private sealed class WorkerSettings;

        /// <summary>Allows every queue administration request.</summary>
        private sealed class AllowAll : IQueueAdministrationPolicy
        {
            public ValueTask<IReadOnlyList<Abstractions.CQRS.ValidationError>> ValidateAsync(IQueueAdministrationRequest request, CancellationToken cancellationToken)
                => ValueTask.FromResult<IReadOnlyList<Abstractions.CQRS.ValidationError>>([]);
        }

        /// <summary>A second module with a worker, scanning the same assembly.</summary>
        [SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Created by AddPolochon, through dependency injection.")]
        private sealed class SecondWorkerModule : WorkerModule
        {
            public const string Name2 = "second-worker";

            public SecondWorkerModule()
                : base(Name2)
            {
            }
        }
    }
}
