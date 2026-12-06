using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Modules;
using Xunit;

namespace Polochon.Messaging.AzureQueue.Tests
{
    /// <summary>
    /// Tests for the names <c>WithAzureQueueInbox</c> gives a module's queues: named after the module by
    /// default (<c>{module}-inbox</c>, <c>{module}-poison</c>, in kebab-case), explicit names kept, and the
    /// options never changed, so one instance serves every module.
    /// </summary>
    public sealed class QueueNamingTests
    {
        private const string Endpoint = "https://account.queue.core.windows.net";

        /// <summary>Queue names left unset are named after the module, in kebab-case.</summary>
        [Fact(DisplayName = "Unset queue names are named after the module")]
        public async Task UnsetNamesAreNamedAfterTheModule()
        {
            var options = new PersistentInboxOptions { QueueEndpoint = Endpoint };
            await using var provider = Build(p => p.Declare<OrderHistoryModule>(m => m.WithAzureQueueInbox(options)).Host<OrderHistoryModule>());
            var module = await StartAsync<OrderHistoryModule>(provider);

            Assert.Equal(
                [
                    new QueueLocation(ModuleQueue.Inbox, "Azure Storage Queue", "account.queue.core.windows.net/order-history-inbox"),
                    new QueueLocation(ModuleQueue.PoisonQueue, "Azure Storage Queue", "account.queue.core.windows.net/order-history-poison"),
                ],
                module.GetRequiredService<IEnumerable<QueueLocation>>());
            Assert.Null(options.InboxQueueName);
            Assert.Null(options.PoisonQueueName);
        }

        /// <summary>Names set in the options are kept.</summary>
        [Fact(DisplayName = "Explicit queue names are kept")]
        public async Task ExplicitNamesAreKept()
        {
            var options = new PersistentInboxOptions { QueueEndpoint = Endpoint, InboxQueueName = "history", PoisonQueueName = "error-queue" };
            await using var provider = Build(p => p.Host<OrderHistoryModule>(h => h.WithAzureQueueInbox(options)));
            var module = await StartAsync<OrderHistoryModule>(provider);

            Assert.Equal(
                ["account.queue.core.windows.net/history", "account.queue.core.windows.net/error-queue"],
                module.GetRequiredService<IEnumerable<QueueLocation>>().Select(x => x.Address));
        }

        /// <summary>One options instance serves several modules, each getting its own queues.</summary>
        [Fact(DisplayName = "One options instance gives each module its own queues")]
        public async Task SharedOptionsGiveEachModuleItsOwnQueues()
        {
            var options = new PersistentInboxOptions { QueueEndpoint = Endpoint };
            await using var provider = Build(p => p
                .Declare<OrderHistoryModule>(m => m.WithAzureQueueInbox(options))
                .Declare<CatalogModule>(m => m.WithAzureQueueInbox(options))
                .Host<OrderHistoryModule>());

            await Lifecycle(provider).StartAsync(CancellationToken.None);

            var catalog = (ModuleBase)provider.GetServices<IModularModule>().Single(x => x.Name == "Catalog");
            Assert.Equal(
                ["account.queue.core.windows.net/catalog-inbox", "account.queue.core.windows.net/catalog-poison"],
                catalog.GetRequiredService<IEnumerable<QueueLocation>>().Select(x => x.Address));
        }

        /// <summary>Two modules given the same poison queue fail the host's startup, naming both.</summary>
        [Fact(DisplayName = "Two modules with the same poison queue fail the host's startup")]
        public async Task SharedPoisonQueueFailsAtStartup()
        {
            var options = new PersistentInboxOptions { QueueEndpoint = Endpoint, PoisonQueueName = "error-queue" };
            await using var provider = Build(p => p
                .Declare<OrderHistoryModule>(m => m.WithAzureQueueInbox(options))
                .Declare<CatalogModule>(m => m.WithAzureQueueInbox(options))
                .Host<OrderHistoryModule>());

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => Lifecycle(provider).StartAsync(CancellationToken.None));

            Assert.Contains("account.queue.core.windows.net/error-queue", exception.Message, StringComparison.Ordinal);
            Assert.Contains("module 'OrderHistory' (PoisonQueue)", exception.Message, StringComparison.Ordinal);
            Assert.Contains("module 'Catalog' (PoisonQueue)", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>An invalid explicit name fails when the module starts, naming the option.</summary>
        [Fact(DisplayName = "An invalid queue name fails when the module starts")]
        public async Task InvalidNameFailsAtStartup()
        {
            var options = new PersistentInboxOptions { QueueEndpoint = Endpoint, InboxQueueName = "Order_History" };
            await using var provider = Build(p => p.Host<OrderHistoryModule>(h => h.WithAzureQueueInbox(options)));
            var module = provider.GetServices<IModularModule>().Single();

            var exception = await Assert.ThrowsAsync<ArgumentException>(() => module.InitializeAsync());

            Assert.Contains("'Order_History' is not a valid Azure Storage queue name for module 'OrderHistory' (InboxQueueName)", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A development storage connection string is reported by its endpoint, never its key.</summary>
        /// <param name="endpoint">The queue endpoint option.</param>
        /// <param name="account">The expected account part of the address.</param>
        [Theory(DisplayName = "A development storage endpoint is reported without its key")]
        [InlineData("UseDevelopmentStorage=true", "devstoreaccount1")]
        [InlineData("DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=c2VjcmV0;QueueEndpoint=http://azurite:10001/devstoreaccount1;", "azurite:10001/devstoreaccount1")]
        [InlineData("DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=c2VjcmV0;", "devstoreaccount1")]
        public async Task DevelopmentStorageIsReportedWithoutKey(string endpoint, string account)
        {
            var options = new PersistentInboxOptions { QueueEndpoint = endpoint };
            await using var provider = Build(p => p.Host<OrderHistoryModule>(h => h.WithAzureQueueInbox(options)));
            var module = await StartAsync<OrderHistoryModule>(provider);

            var inbox = module.GetRequiredService<IEnumerable<QueueLocation>>().First();
            Assert.Equal($"{account}/order-history-inbox", inbox.Address);
            Assert.DoesNotContain("c2VjcmV0", inbox.Address, StringComparison.Ordinal);
        }

        private static ServiceProvider Build(Action<PolochonBuilder> configure)
        {
            var services = new ServiceCollection();
            _ = services.AddLogging();
            _ = services.AddPolochon(configure);
            return services.BuildServiceProvider();
        }

        private static async Task<TModule> StartAsync<TModule>(IServiceProvider provider)
            where TModule : ModuleBase
        {
            var module = provider.GetServices<IModularModule>().OfType<TModule>().Single();
            await module.InitializeAsync();
            return module;
        }

        // The core's lifecycle service (internal there) initializes the modules and runs the cross-module checks.
        private static IHostedService Lifecycle(IServiceProvider provider)
            => provider.GetServices<IHostedService>().Single(x => x.GetType().Name == "LifecycleService");

        private sealed class OrderHistoryModule : ModuleBase
        {
            public OrderHistoryModule()
                : base("OrderHistory", [])
            {
            }
        }

        private sealed class CatalogModule : ModuleBase
        {
            public CatalogModule()
                : base("Catalog", [])
            {
            }
        }
    }
}
