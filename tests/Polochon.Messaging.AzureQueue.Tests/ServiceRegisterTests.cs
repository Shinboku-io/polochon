using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Modules;
using Xunit;

namespace Polochon.Messaging.AzureQueue.Tests
{
    /// <summary>
    /// Tests for <see cref="ServiceRegister.WithAzureQueueInbox(IHostedModuleBuilder, PersistentInboxOptions)"/>
    /// and <see cref="ServiceRegister.WithAzureQueueInbox(IModuleDeclaration, PersistentInboxOptions)"/>: the module-builder
    /// extensions that swap a module's default in-memory <see cref="IInbox"/> and
    /// <see cref="IPoisonQueue"/> for an Azure Storage Queue-backed pair.
    /// </summary>
    public sealed class ServiceRegisterTests
    {
        private sealed class FakeModule : ModuleBase
        {
            public FakeModule()
                : base("fake-azure-queue", [typeof(FakeModule).Assembly])
            {
            }
        }

        private static PersistentInboxOptions CreateOptions() => new()
        {
            QueueEndpoint = "https://fake.queue.core.windows.net",
            InboxQueueName = "inbox",
        };

        /// <summary><c>WithAzureQueueInbox</c> makes the module resolve an <see cref="AzureQueueInbox"/> as its <see cref="IInbox"/>.</summary>
        [Fact]
        public async Task WithAzureQueueInbox_MakesModuleResolveAzureQueueInbox_AsIInbox()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            _ = services.AddPolochon(p => p.Host<FakeModule>(h => h.WithAzureQueueInbox(CreateOptions())));

            using var provider = services.BuildServiceProvider();
            var module = (FakeModule)provider.GetRequiredService<IModularModule>();
            await module.InitializeAsync();

            Assert.IsType<AzureQueueInbox>(module.GetRequiredService<IInbox>());
        }

        /// <summary>
        /// A module declared with <c>WithAzureQueueInbox</c> and hosted here resolves an
        /// <see cref="AzureQueueInbox"/> as its <see cref="IInbox"/>, and the Azure error queue as its <see cref="IPoisonQueue"/>.
        /// </summary>
        [Fact(DisplayName = "A module declared with WithAzureQueueInbox and hosted resolves the Azure inbox and error queue")]
        public async Task DeclaredWithAzureQueueInboxAndHostedResolvesAzureInboxAndErrorQueue()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            _ = services.AddPolochon(p => p
                .Declare<FakeModule>(m => m.WithAzureQueueInbox(CreateOptions()))
                .Host<FakeModule>());

            using var provider = services.BuildServiceProvider();
            var module = (FakeModule)provider.GetRequiredService<IModularModule>();
            await module.InitializeAsync();

            Assert.IsType<AzureQueueInbox>(module.GetRequiredService<IInbox>());
            Assert.IsType<AzureQueuePoisonQueue>(module.GetRequiredService<IPoisonQueue>());
        }

        /// <summary>
        /// <c>WithAzureQueueInbox</c> registers the Azure error queue as the module's
        /// <see cref="IPoisonQueue"/>, and each is also resolved as its own monitor.
        /// </summary>
        [Fact(DisplayName = "WithAzureQueueInbox registers the Azure error queue, and both monitors")]
        public async Task WithAzureQueueInboxRegistersErrorQueueAndMonitors()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            _ = services.AddPolochon(p => p.Host<FakeModule>(h => h.WithAzureQueueInbox(CreateOptions())));

            using var provider = services.BuildServiceProvider();
            var module = (FakeModule)provider.GetRequiredService<IModularModule>();
            await module.InitializeAsync();

            var errorQueue = Assert.IsType<AzureQueuePoisonQueue>(module.GetRequiredService<IPoisonQueue>());
            Assert.Same(module.GetRequiredService<IInbox>(), module.GetRequiredService<IInboxMonitor>());
            Assert.Same(errorQueue, module.GetRequiredService<IPoisonQueueMonitor>());
        }

        /// <summary><c>WithAzureQueueInbox</c> returns the same builder instance for chaining.</summary>
        [Fact]
        public void WithAzureQueueInbox_ReturnsSameBuilderInstance()
        {
            var services = new ServiceCollection();

            _ = services.AddPolochon(p => p.Host<FakeModule>(h => Assert.Same(h, h.WithAzureQueueInbox(CreateOptions()))));
        }

        /// <summary><c>WithAzureQueueInbox</c> throws when given a null options instance.</summary>
        [Fact]
        public void WithAzureQueueInbox_WithNullOptions_Throws()
        {
            var services = new ServiceCollection();

            Assert.Throws<ArgumentNullException>(() => services.AddPolochon(p => p.Host<FakeModule>(h => h.WithAzureQueueInbox(null!))));
        }

        /// <summary><c>WithAzureQueueInbox</c> refuses invalid options at registration, not when the module first resolves its inbox.</summary>
        [Theory(DisplayName = "WithAzureQueueInbox rejects invalid options")]
        [InlineData(0, 60)]
        [InlineData(5, 0)]
        [InlineData(5, 8 * 24 * 3600)]
        public void WithAzureQueueInboxRejectsInvalidOptions(int warningThreshold, int visibilitySeconds)
        {
            var services = new ServiceCollection();
            var options = CreateOptions();
            options.DequeueCountWarningThreshold = warningThreshold;
            options.VisibilityTimeout = TimeSpan.FromSeconds(visibilitySeconds);

            _ = Assert.Throws<ArgumentOutOfRangeException>(() => services.AddPolochon(p => p.Host<FakeModule>(h => h.WithAzureQueueInbox(options))));
        }

        /// <summary>The obsolete <c>MaxDequeueCount</c> still compiles, and now only sets the warning threshold.</summary>
        [Fact(DisplayName = "MaxDequeueCount forwards to the dequeue count warning threshold")]
        public void MaxDequeueCountForwardsToWarningThreshold()
        {
            var options = CreateOptions();
#pragma warning disable CS0618 // Testing the obsolete member on purpose.
            options.MaxDequeueCount = 12;
            Assert.Equal(12, options.DequeueCountWarningThreshold);
            Assert.Equal(12, options.MaxDequeueCount);
#pragma warning restore CS0618
        }
    }
}
