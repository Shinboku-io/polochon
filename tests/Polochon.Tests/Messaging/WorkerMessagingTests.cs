using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Abstractions.Results;
using Polochon.Messaging;
using Polochon.Modules;
using Polochon.Tests.Domain;
using Polochon.Tests.Modules;
using Polochon.Tests.Workers;
using Xunit;

namespace Polochon.Tests.Messaging
{
    /// <summary>
    /// Tests for worker messages: how a module sends them (<see cref="IWorkerMessageSender"/>, the
    /// <see cref="IntegrationEventToWorkerMessageHandler{TEvent, TMessage}"/> mapper), how the event bus relays
    /// them to the module's own worker inbox, and how a Worker processes that inbox - on request
    /// (<c>DrainWorkersAsync</c>, <c>RunWorkerAsync</c>) or continuously.
    /// </summary>
    public sealed class WorkerMessagingTests
    {
        /// <summary>
        /// <c>DrainWorkersAsync</c> hands every worker message to its handler, each in a scope of its own, as the
        /// system identity, and reports the drain per module.
        /// </summary>
        [Fact(DisplayName = "DrainWorkersAsync handles every worker message as the system identity")]
        public async Task DrainWorkersAsyncHandlesEveryMessage()
        {
            await using var provider = await StartAsync(p => WorkerRegistrationTests.Declare(p).Worker<WorkerModule>());
            var module = Module(provider);
            await SeedAsync(module, new DoWork("a"), new DoWork("b"));

            var results = await provider.DrainWorkersAsync();

            Assert.Equal(new InboxDrainResult(2, 0), Assert.Single(results, x => x.Key == WorkerModule.ModuleName).Value);
            var log = module.GetRequiredService<WorkLog>();
            Assert.Equal(["a", "b"], log.Done);
            Assert.Equal($"{WorkerModule.ModuleName} worker", log.HandledAs);
            Assert.Equal(0, await WorkerInboxMonitor(module).CountAsync(CancellationToken.None));
        }

        /// <summary>
        /// A worker message the handler says is invalid, an integration event, and a worker message no handler
        /// handles go to the worker poison queue; a failing valid message stays in the worker inbox, retried.
        /// </summary>
        [Fact(DisplayName = "A Worker settles worker messages as an inbox processor does")]
        public async Task WorkerSettlesMessagesAsAnInboxProcessor()
        {
            await using var provider = await StartAsync(p => WorkerRegistrationTests.Declare(p).Worker<WorkerModule>());
            var module = Module(provider);
            await SeedAsync(module, new DoWork("poison"), new TestIntegrationEvent("wrong queue"), new UnhandledWork(), new DoWork("boom"), new DoWork("ok"));

            var result = Assert.Single(await provider.DrainWorkersAsync()).Value;

            Assert.Equal(5, result.Processed);
            Assert.Equal(4, result.Failed);
            Assert.Equal(3, result.DeadLettered);
            Assert.Equal(ResultCode.UnexpectedError, Assert.IsType<WorkerMessageHandlingException>(result.Error).Result.Result);
            Assert.Equal(["ok"], module.GetRequiredService<WorkLog>().Done);

            var poisoned = (await WorkerPoisonQueue(module).PeekAsync(null, 10, CancellationToken.None)).Messages;
            Assert.Equal(3, poisoned.Count);
            Assert.Contains(nameof(PoisonMessageException), poisoned[1].LastError, StringComparison.Ordinal);
            Assert.Contains("a worker inbox only holds worker messages", poisoned[1].LastError, StringComparison.Ordinal);
            Assert.Contains("No worker message handler", poisoned[2].LastError, StringComparison.Ordinal);

            // The failing one stays, hidden until its retry delay passes.
            var waiting = Assert.Single((await WorkerInboxMonitor(module).PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.NotNull(waiting.VisibleAt);
            Assert.Equal(0, await module.GetRequiredService<IPoisonQueueMonitor>().CountAsync(CancellationToken.None));
        }

        /// <summary>A Worker stops a drain after several valid worker messages in a row failed.</summary>
        [Fact(DisplayName = "A Worker drain stops after three failing worker messages in a row")]
        public async Task WorkerDrainStopsAfterConsecutiveFailures()
        {
            await using var provider = await StartAsync(p => WorkerRegistrationTests.Declare(p).Worker<WorkerModule>());
            var module = Module(provider);
            await SeedAsync(module, new DoWork("boom"), new DoWork("boom"), new DoWork("boom"), new DoWork("late"));

            var result = Assert.Single(await provider.DrainWorkersAsync()).Value;

            Assert.Equal(new InboxDrainResult(3, 3), result with { Error = null });
            Assert.Empty(module.GetRequiredService<WorkLog>().Done);
        }

        /// <summary>A Worker processes its worker inbox only: its module's inbox is not drained here.</summary>
        [Fact(DisplayName = "A Worker never processes its module's inbox")]
        public async Task WorkerNeverProcessesTheInbox()
        {
            await using var provider = await StartAsync(p => WorkerRegistrationTests.Declare(p).Worker<WorkerModule>());
            var module = Module(provider);
            await module.GetRequiredService<IInboxWriter>().PublishMessageAsync(new WorkRequested("not here"), CancellationToken.None);

            _ = await provider.DrainWorkersAsync();
            var drain = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.DrainInboxAsync<WorkerModule>());
            var process = await Assert.ThrowsAsync<InvalidOperationException>(() => module.ProcessInboxAsync());

            Assert.Equal(1, await module.GetRequiredService<IInboxMonitor>().CountAsync(CancellationToken.None));
            Assert.Contains("runs as a Worker in this process", drain.Message, StringComparison.Ordinal);
            Assert.Contains("runs as a Worker in this process", process.Message, StringComparison.Ordinal);
            Assert.Empty(await provider.DrainInboxesAsync());
        }

        /// <summary>A worker message found in a module's inbox is in the wrong queue: a Host moves it to the poison queue.</summary>
        [Fact(DisplayName = "A worker message in an inbox goes to the poison queue")]
        public async Task WorkerMessageInAnInboxIsPoisoned()
        {
            await using var provider = await StartAsync(p => WorkerRegistrationTests.Declare(p).Host<WorkerModule>(h => h.WithoutInboxProcessing()));
            var module = Module(provider);
            await module.GetRequiredService<IInboxWriter>().PublishMessageAsync(new DoWork("wrong queue"), CancellationToken.None);

            var result = await provider.DrainInboxAsync<WorkerModule>();

            Assert.Equal(1, result.DeadLettered);
            var poisoned = Assert.Single((await module.GetRequiredService<IPoisonQueueMonitor>().PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.Contains("an inbox only holds integration events", poisoned.LastError, StringComparison.Ordinal);
        }

        /// <summary><c>RunWorkerAsync</c> returns 0 when every worker message is handled, and stops the host.</summary>
        [Fact(DisplayName = "RunWorkerAsync returns 0 when every worker message is handled")]
        public async Task RunWorkerAsyncReturnsZero()
        {
            var inbox = new TestDurableInbox(new TestDurablePoisonQueue());
            await inbox.PublishMessageAsync(new DoWork("done"), CancellationToken.None);
            using var host = BuildHost(p => DeclareSharing(p, inbox).Worker<WorkerModule>());

            Assert.Equal(0, await host.RunWorkerAsync());
            Assert.False(host.IsRunning);
            Assert.Equal(0, await inbox.CountAsync(CancellationToken.None));
        }

        /// <summary><c>RunWorkerAsync</c> returns 1 when a worker message fails.</summary>
        [Fact(DisplayName = "RunWorkerAsync returns 1 when a worker message fails")]
        public async Task RunWorkerAsyncReturnsOne()
        {
            var inbox = new TestDurableInbox(new TestDurablePoisonQueue());
            await inbox.PublishMessageAsync(new DoWork("boom"), CancellationToken.None);
            using var host = BuildHost(p => DeclareSharing(p, inbox).Worker<WorkerModule>());

            Assert.Equal(1, await host.RunWorkerAsync());
            Assert.False(host.IsRunning);
        }

        /// <summary><c>RunWorkerAsync</c> returns 2 when no module runs as a Worker processing on request.</summary>
        /// <param name="continuous">Whether the process runs the module as a continuous Worker, rather than as a Host.</param>
        [Theory(DisplayName = "RunWorkerAsync returns 2 without a Worker processing on request")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RunWorkerAsyncReturnsTwoWithoutAWorker(bool continuous)
        {
            using var host = BuildHost(p => _ = continuous
                ? WorkerRegistrationTests.Declare(p).Worker<WorkerModule>(w => w.WithContinuousProcessing())
                : WorkerRegistrationTests.Declare(p).Host<WorkerModule>());

            Assert.Equal(2, await host.RunWorkerAsync());
            Assert.False(host.IsRunning);
            Assert.Contains(
                host.Services.GetFakeLogCollector().GetSnapshot(),
                record => record.Level == LogLevel.Critical && record.Message.Contains("no module runs here as a Worker processing on request", StringComparison.Ordinal));
        }

        /// <summary><c>RunWorkerAsync</c> returns 2 when the host cannot start, and still stops it.</summary>
        [Fact(DisplayName = "RunWorkerAsync returns 2 when the host cannot start")]
        public async Task RunWorkerAsyncReturnsTwoWhenTheHostCannotStart()
        {
            using var host = BuildHost(p => WorkerRegistrationTests.Declare(p).Worker<WorkerModule>(w => w.ConfigureModule((_, _, _) => throw new InvalidOperationException("broken"))));

            Assert.Equal(2, await host.RunWorkerAsync());
            Assert.False(host.IsRunning);
        }

        /// <summary>
        /// A continuous Worker processes its worker inbox until the process stops, and drains leave it alone.
        /// </summary>
        [Fact(DisplayName = "A continuous Worker processes its worker inbox, and drains leave it alone")]
        public async Task ContinuousWorkerProcessesItsWorkerInbox()
        {
            using var host = BuildHost(p => WorkerRegistrationTests.Declare(p).Worker<WorkerModule>(w => w.WithContinuousProcessing(new InboxProcessingOptions { Clock = TimeSpan.FromMilliseconds(20) })));
            await host.StartAsync();
            try
            {
                var module = Module(host.Services);
                await WorkerInbox(module).PublishMessageAsync(new DoWork("continuous"), CancellationToken.None);
                await WaitUntilAsync(() => module.GetRequiredService<WorkLog>().Done.Count == 1);

                Assert.Equal(["continuous"], module.GetRequiredService<WorkLog>().Done);
                Assert.Empty(await host.Services.DrainWorkersAsync());
            }
            finally
            {
                await host.StopAsync();
            }
        }

        /// <summary>The sender writes a worker message the module handles to its outbox at once.</summary>
        [Fact(DisplayName = "IWorkerMessageSender writes a worker message to the module's outbox")]
        public async Task SenderWritesToTheOutbox()
        {
            await using var provider = await StartAsync(p => WorkerRegistrationTests.Declare(p).Host<WorkerModule>(h => h.WithoutInboxProcessing()));
            var module = Module(provider);
            using var scope = module.ServiceProvider.CreateScope();
            var sender = scope.ServiceProvider.GetRequiredService<IWorkerMessageSender>();

            Assert.True(sender.Validate(new DoWork("x")).IsValid);
            await sender.SendAsync(new DoWork("x"), CancellationToken.None);

            var pending = Assert.Single((await module.GetRequiredService<IOutboxMonitor>().PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.Contains(nameof(DoWork), pending.MessageType, StringComparison.Ordinal);
        }

        /// <summary>
        /// The sender refuses, writing nothing, a worker message of a module without a worker inbox, or of a
        /// type the module does not handle.
        /// </summary>
        [Fact(DisplayName = "IWorkerMessageSender refuses a message the module cannot send")]
        public async Task SenderRefusesWhatTheModuleCannotSend()
        {
            await using var withoutWorker = await StartAsync(p => p.Declare<WorkerModule>(m => m.WithTestDurableInbox()).Host<WorkerModule>(h => h.WithoutInboxProcessing()));
            await using var withWorker = await StartAsync(p => WorkerRegistrationTests.Declare(p).Host<WorkerModule>(h => h.WithoutInboxProcessing()));

            var noInbox = await Assert.ThrowsAsync<InvalidWorkerMessageException>(() => Sender(withoutWorker).SendAsync(new DoWork("x"), CancellationToken.None).AsTask());
            var unhandled = await Assert.ThrowsAsync<InvalidWorkerMessageException>(() => Sender(withWorker).SendAsync(new UnhandledWork(), CancellationToken.None).AsTask());

            Assert.Contains("declares no worker inbox", noInbox.Message, StringComparison.Ordinal);
            _ = Assert.IsType<DoWork>(noInbox.WorkerMessage);
            Assert.Contains("has no worker message handler", unhandled.Message, StringComparison.Ordinal);
            Assert.False(unhandled.Validation.IsValid);
            Assert.Equal(0, await Module(withoutWorker).GetRequiredService<IOutboxMonitor>().CountAsync(CancellationToken.None));
            Assert.Equal(0, await Module(withWorker).GetRequiredService<IOutboxMonitor>().CountAsync(CancellationToken.None));
            _ = Assert.Throws<ArgumentNullException>(() => Sender(withWorker).Validate(null!));
        }

        /// <summary>
        /// The event bus delivers a worker message of a module's outbox to that module's own worker inbox, and to
        /// no module's inbox; a facade relays it too.
        /// </summary>
        /// <param name="facade">Whether the relaying process only knows the module, as a facade.</param>
        [Theory(DisplayName = "The event bus relays a worker message to its module's own worker inbox")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EventBusRelaysToTheOwnWorkerInbox(bool facade)
        {
            var workerInbox = new TestDurableInbox(new TestDurablePoisonQueue());
            await using var provider = await StartAsync(p =>
            {
                _ = DeclareSharing(p, workerInbox).Declare<RequesterModule>(m => m.WithTestDurableInbox()).Host<RequesterModule>(h => h.WithoutInboxProcessing());
                if (!facade)
                {
                    _ = p.Host<WorkerModule>(h => h.WithoutInboxProcessing());
                }
            });
            var module = Module(provider);
            await module.GetRequiredService<IOutboxWriter>().PublishMessageAsync(new DoWork("relayed"), CancellationToken.None);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.Equal(1, await workerInbox.CountAsync(CancellationToken.None));
            Assert.Equal(0, await module.GetRequiredService<IOutboxMonitor>().CountAsync(CancellationToken.None));
            Assert.Equal(0, await module.GetRequiredService<IInboxMonitor>().CountAsync(CancellationToken.None));
            Assert.Equal(0, await provider.GetServices<IModularModule>().OfType<RequesterModule>().Single().GetRequiredService<IInboxMonitor>().CountAsync(CancellationToken.None));
        }

        /// <summary>
        /// A worker message whose module has no worker inbox here is kept in the outbox for its worker inbox
        /// (destination <c>{module}#worker</c>), retried, never dropped.
        /// </summary>
        [Fact(DisplayName = "A worker message without a worker inbox to go to stays in the outbox")]
        public async Task WorkerMessageWithoutWorkerInboxStaysInTheOutbox()
        {
            await using var provider = await StartAsync(p => p.Declare<WorkerModule>(m => m.WithTestDurableInbox()).Host<WorkerModule>(h => h.WithoutInboxProcessing()));
            var module = Module(provider);
            await module.GetRequiredService<IOutboxWriter>().PublishMessageAsync(new DoWork("nowhere"), CancellationToken.None);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            var pending = Assert.Single((await module.GetRequiredService<IOutboxMonitor>().PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.Equal([EventBus.WorkerDestination(WorkerModule.ModuleName)], pending.Destinations);
            Assert.Equal("worker-module#worker", EventBus.WorkerDestination(WorkerModule.ModuleName));
            Assert.NotNull(pending.VisibleAt);
        }

        /// <summary>
        /// The two hops, across two processes: a Host with the event bus relays an integration event to the
        /// module's inbox, its pump maps it to a worker message, its outbox relays that to the module's worker
        /// inbox, and a separate Worker process drains it with a service only the Worker registers.
        /// </summary>
        [Fact(DisplayName = "Two hops: an event mapped by a Host to a worker message handled by a separate Worker")]
        public async Task TwoHopsAcrossTwoProcesses()
        {
            var inbox = new TestDurableInbox(new TestDurablePoisonQueue());
            var workerInbox = new TestDurableInbox(new TestDurablePoisonQueue());
            var requesterInbox = new TestDurableInbox(new TestDurablePoisonQueue());
            void Declarations(PolochonBuilder p) => _ = p
                .Declare<WorkerModule>(m => m
                    .WithTestDurableInbox(_ => inbox)
                    .WithWorker(w => w.ConfigureInfrastructure((s, _, _) => s.AddKeyedSingleton<IPoisonQueue, TestDurablePoisonQueue>(PolochonQueueKeys.Worker)).WithDurableInbox(_ => workerInbox)))
                .Declare<RequesterModule>(m => m.WithTestDurableInbox(_ => requesterInbox));

            // The web front: hosts both modules, runs the event bus.
            await using var web = await StartAsync(p =>
            {
                Declarations(p);
                _ = p.Host<WorkerModule>(h => h.WithoutInboxProcessing()).Host<RequesterModule>(h => h.WithoutInboxProcessing());
            });

            // The job: runs the module as a Worker; the requester is a facade.
            await using var job = await StartAsync(p =>
            {
                Declarations(p);
                _ = p.Worker<WorkerModule>();
            });

            var requester = web.GetServices<IModularModule>().OfType<RequesterModule>().Single();
            var hosted = Module(web);
            await requester.GetRequiredService<IOutboxWriter>().PublishMessageAsync(new WorkRequested("restart pod"), CancellationToken.None);

            // Hop 1: the event bus delivers the event to the module's inbox; the Host maps it to a worker
            // message, which the event bus relays from the module's outbox to its worker inbox.
            await web.GetRequiredService<EventBus>().RelayPendingMessagesAsync();
            Assert.Equal(1, await inbox.CountAsync(CancellationToken.None));
            var drained = await web.DrainInboxAsync<WorkerModule>();
            Assert.Equal(new InboxDrainResult(1, 0), drained);
            Assert.Null(hosted.GetService<WorkLog>());
            Assert.Equal(1, await workerInbox.CountAsync(CancellationToken.None));

            // Hop 2: the Worker, in its own process, handles it.
            Assert.Equal(new InboxDrainResult(1, 0), Assert.Single(await job.DrainWorkersAsync()).Value);
            Assert.Equal(["restart pod"], Module(job).GetRequiredService<WorkLog>().Done);
            Assert.Equal(0, await workerInbox.CountAsync(CancellationToken.None));
        }

        private static PolochonBuilder DeclareSharing(PolochonBuilder p, TestDurableInbox workerInbox)
            => p.Declare<WorkerModule>(m => m
                .WithTestDurableInbox()
                .WithWorker(w => w
                    .ConfigureInfrastructure((s, _, _) => s.AddKeyedSingleton<IPoisonQueue, TestDurablePoisonQueue>(PolochonQueueKeys.Worker))
                    .WithDurableInbox(_ => workerInbox)));

        private static IWorkerMessageSender Sender(IServiceProvider provider)
            => Module(provider).ServiceProvider.CreateScope().ServiceProvider.GetRequiredService<IWorkerMessageSender>();

        private static WorkerModule Module(IServiceProvider provider)
            => provider.GetServices<IModularModule>().OfType<WorkerModule>().Single();

        private static IInbox WorkerInbox(ModuleBase module)
            => module.ServiceProvider.GetRequiredKeyedService<IInbox>(PolochonQueueKeys.Worker);

        private static IInboxMonitor WorkerInboxMonitor(ModuleBase module)
            => module.ServiceProvider.GetRequiredKeyedService<IInboxMonitor>(PolochonQueueKeys.Worker);

        private static IPoisonQueueMonitor WorkerPoisonQueue(ModuleBase module)
            => module.ServiceProvider.GetRequiredKeyedService<IPoisonQueueMonitor>(PolochonQueueKeys.Worker);

        private static async Task SeedAsync(ModuleBase module, params IQueuedMessage[] messages)
        {
            foreach (var message in messages)
            {
                await WorkerInbox(module).PublishMessageAsync(message, CancellationToken.None);
            }
        }

        private static async Task<ServiceProvider> StartAsync(Action<PolochonBuilder> configure)
        {
            var services = new ServiceCollection().AddLogging();
            _ = services.AddPolochon(configure);
            var provider = services.BuildServiceProvider();

            // Only the lifecycle service: the event bus and the pumps must not run concurrently with the test.
            await provider.GetServices<IHostedService>().OfType<LifecycleService>().Single().StartAsync(CancellationToken.None);
            return provider;
        }

        private static ServiceProviderHost BuildHost(Action<PolochonBuilder> configure)
        {
            var services = new ServiceCollection().AddFakeLogging();
            _ = services.AddPolochon(configure);
            return new ServiceProviderHost(services.BuildServiceProvider());
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!condition() && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }
        }

        /// <summary>A worker message no handler handles.</summary>
        private sealed record UnhandledWork : IWorkerMessage;

        /// <summary>A module publishing <see cref="WorkRequested"/>, handling nothing.</summary>
        private sealed class RequesterModule : ModuleBase
        {
            public RequesterModule()
                : base("requester", [])
            {
            }
        }

        /// <summary>A minimal host: starts and stops the registered hosted services, in order.</summary>
        private sealed class ServiceProviderHost(ServiceProvider services) : IHost
        {
            public IServiceProvider Services => services;

            public bool IsRunning { get; private set; }

            public async Task StartAsync(CancellationToken cancellationToken = default)
            {
                IsRunning = true;
                foreach (var hosted in services.GetServices<IHostedService>())
                {
                    await hosted.StartAsync(cancellationToken);
                }
            }

            public async Task StopAsync(CancellationToken cancellationToken = default)
            {
                foreach (var hosted in services.GetServices<IHostedService>().Reverse())
                {
                    await hosted.StopAsync(cancellationToken);
                }

                IsRunning = false;
            }

            public void Dispose() => services.Dispose();
        }
    }
}
