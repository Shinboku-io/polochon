using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Modules;
using Xunit;

namespace Polochon.Tests.Modules
{
    /// <summary>
    /// Tests for the startup check that no two modules share a queue: each module's queues report where
    /// they are (<see cref="QueueLocation"/>), and the host refuses to start when two modules report one.
    /// </summary>
    public sealed class SharedQueueCheckTests
    {
        /// <summary>Two modules reporting the same queue fail the host's startup, naming both.</summary>
        [Fact(DisplayName = "Two modules sharing a queue fail the host's startup")]
        public async Task SharedQueueFailsAtStartup()
        {
            await using var provider = Build(
                new QueueLocation(ModuleQueue.PoisonQueue, "Test", "account/error-queue"),
                new QueueLocation(ModuleQueue.PoisonQueue, "Test", "ACCOUNT/Error-Queue"));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => Lifecycle(provider).StartAsync(CancellationToken.None));

            Assert.Contains("account/error-queue", exception.Message, StringComparison.Ordinal);
            Assert.Contains("module 'first' (PoisonQueue)", exception.Message, StringComparison.Ordinal);
            Assert.Contains("module 'second' (PoisonQueue)", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>Queues at different addresses, or of different technologies, are not shared.</summary>
        [Fact(DisplayName = "Queues at different addresses or technologies start")]
        public async Task DistinctQueuesStart()
        {
            await using var provider = Build(
                new QueueLocation(ModuleQueue.Inbox, "Test", "account/first-inbox"),
                new QueueLocation(ModuleQueue.Inbox, "Other", "account/first-inbox"));

            await Lifecycle(provider).StartAsync(CancellationToken.None);
        }

        private static ServiceProvider Build(QueueLocation first, QueueLocation second)
        {
            var services = new ServiceCollection();
            _ = services.AddLogging();
            _ = services.AddPolochon(p => p
                .Host<FirstModule>(h => h.ConfigureModule((s, _, _) => s.AddSingleton(first)))
                .Host<SecondModule>(h => h.ConfigureModule((s, _, _) => s.AddSingleton(second))));
            return services.BuildServiceProvider();
        }

        private static LifecycleService Lifecycle(IServiceProvider provider)
            => provider.GetServices<IHostedService>().OfType<LifecycleService>().Single();

        private sealed class FirstModule : ModuleBase
        {
            public FirstModule()
                : base("first", [])
            {
            }
        }

        private sealed class SecondModule : ModuleBase
        {
            public SecondModule()
                : base("second", [])
            {
            }
        }
    }
}
