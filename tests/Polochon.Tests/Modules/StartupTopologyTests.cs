using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Modules;
using Polochon.Tests.Persistence;
using Polochon.Tests.Workers;
using Xunit;

namespace Polochon.Tests.Modules
{
    /// <summary>
    /// Tests the line the host logs at startup for each module: how it runs here, where each of its queue pairs
    /// is, and who relays its outbox.
    /// </summary>
    public sealed class StartupTopologyTests
    {
        private const string Account = "acct.queue.core.windows.net";

        /// <summary>
        /// The line names each queue pair by the locations its queues report, and says another process relays
        /// the outbox when this one runs without the event bus.
        /// </summary>
        [Fact(DisplayName = "The startup line names each queue's location and who relays the outbox")]
        public async Task StartupLineNamesQueueLocationsAndRelay()
        {
            var services = new ServiceCollection().AddFakeLogging();
            _ = services.AddPolochon(p => p
                .WithoutEventBus()
                .Declare<WorkerModule>(m => m
                    .WithTestDurableInbox()
                    .ConfigureInfrastructure((s, _, _) =>
                    {
                        s.RemoveAll<IOutbox>();
                        _ = s.AddSingleton<IOutbox, RecordingOutbox>()
                            .AddSingleton(new QueueLocation(ModuleQueue.Outbox, "SQL Server", "sql01/app/worker_module.OutboxMessages"))
                            .AddSingleton(new QueueLocation(ModuleQueue.OutboxErrors, "SQL Server", "sql01/app/worker_module.OutboxErrorMessages"))
                            .AddSingleton(new QueueLocation(ModuleQueue.Inbox, "Azure Storage Queue", $"{Account}/worker-module-inbox"))
                            .AddSingleton(new QueueLocation(ModuleQueue.PoisonQueue, "Azure Storage Queue", $"{Account}/worker-module-poison"));
                    })
                    .WithWorker(w => w
                        .ConfigureInfrastructure((s, _, _) => _ = s
                            .AddSingleton(new QueueLocation(ModuleQueue.WorkerInbox, "Azure Storage Queue", $"{Account}/worker-module-worker"))
                            .AddSingleton(new QueueLocation(ModuleQueue.WorkerPoisonQueue, "SQL Server", "sql01/app/worker_module.WorkerPoisonMessages")))
                        .WithTestDurableInbox()))
                .Worker<WorkerModule>());
            await using var provider = services.BuildServiceProvider();

            await provider.GetServices<IHostedService>().OfType<LifecycleService>().Single().StartAsync(CancellationToken.None);

            var line = Assert.Single(provider.GetFakeLogCollector().GetSnapshot(), record => record.Message.StartsWith("Module ", StringComparison.Ordinal));
            Assert.Equal(LogLevel.Information, line.Level);
            Assert.Equal(
                $"Module {WorkerModule.ModuleName}: Worker (worker inbox drained on request); "
                + "outbox SQL Server sql01/app/worker_module.OutboxMessages (errors sql01/app/worker_module.OutboxErrorMessages), relayed by another process; "
                + $"inbox Azure Storage Queue {Account}/worker-module-inbox (poison {Account}/worker-module-poison); "
                + $"worker inbox Azure Storage Queue {Account}/worker-module-worker (poison SQL Server sql01/app/worker_module.WorkerPoisonMessages)",
                line.Message);
        }

        /// <summary>The line is structured: each part is a field of its own, for log queries.</summary>
        [Fact(DisplayName = "The startup line is structured")]
        public async Task StartupLineIsStructured()
        {
            var services = new ServiceCollection().AddFakeLogging();
            _ = services.AddPolochon(p => p.Host<SoloModule>());
            await using var provider = services.BuildServiceProvider();

            await provider.GetServices<IHostedService>().OfType<LifecycleService>().Single().StartAsync(CancellationToken.None);

            var line = Assert.Single(provider.GetFakeLogCollector().GetSnapshot(), record => record.Message.StartsWith("Module ", StringComparison.Ordinal));
            var state = line.StructuredState!.ToDictionary(x => x.Key, x => x.Value);
            Assert.Equal("solo", state["Module"]);
            Assert.Equal("Host (inbox pump on)", state["Mode"]);
            Assert.Equal("memory", state["Outbox"]);
            Assert.Equal("relayed here", state["Relay"]);
            Assert.Equal("memory", state["Inbox"]);
            Assert.False(state.ContainsKey("WorkerInbox"));
        }

        /// <summary>A local module with nothing declared: every queue in memory.</summary>
        private sealed class SoloModule : ModuleBase
        {
            public SoloModule()
                : base("solo", [])
            {
            }
        }
    }
}
