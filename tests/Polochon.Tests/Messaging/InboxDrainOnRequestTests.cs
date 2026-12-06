using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Messaging;
using Polochon.Modules;
using Polochon.Tests.Domain;
using Xunit;
using Recorder = Polochon.Tests.Messaging.InboxProcessorTests.Recorder;

namespace Polochon.Tests.Messaging
{
    /// <summary>
    /// Tests for inboxes processed on request, by Hosts whose message pump is off
    /// (<c>WithoutInboxProcessing</c>): <c>DrainInboxAsync</c>, <c>DrainInboxesAsync</c>,
    /// <c>RunInboxDrainAsync</c>, and how they stay away from inboxes a pump processes. Reuses the
    /// event-to-command handlers declared in <see cref="InboxProcessorTests"/>: <c>"boom"</c> fails.
    /// </summary>
    public sealed class InboxDrainOnRequestTests
    {
        /// <summary>A Host whose message pump is on (the default) is not drained on request.</summary>
        [Fact(DisplayName = "DrainInboxAsync refuses a Host whose message pump is on")]
        public async Task DrainInboxAsyncRefusesAPumpedInbox()
        {
            await using var provider = await StartAsync(p => p.Host<SeededModule>());

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.DrainInboxAsync<SeededModule>());

            Assert.Contains("processed by its message pump", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A module this host does not register cannot be drained here.</summary>
        [Fact(DisplayName = "DrainInboxAsync refuses a module this host does not register")]
        public async Task DrainInboxAsyncRefusesAnUnregisteredModule()
        {
            await using var provider = await StartAsync(p => p.Host<SeededModule>(h => h.WithoutInboxProcessing()));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.DrainInboxAsync<OtherModule>());

            Assert.Contains("OtherModule is not registered in this host", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>
        /// <c>DrainInboxesAsync</c> drains every Host whose pump is off, leaves alone the ones whose
        /// pump is on, and relays once what the drained ones published.
        /// </summary>
        [Fact(DisplayName = "DrainInboxesAsync drains every Host whose pump is off, then relays")]
        public async Task DrainInboxesAsyncDrainsTheInboxesProcessedOnRequest()
        {
            await using var provider = await StartAsync(
                p => p.Host<SeededModule>(h => h.WithoutInboxProcessing()).Host<OtherModule>(),
                "first",
                "second");
            var seeded = provider.GetServices<IModularModule>().OfType<SeededModule>().Single();
            var other = provider.GetServices<IModularModule>().OfType<OtherModule>().Single();
            await other.GetRequiredService<IInboxWriter>().PublishMessageAsync(new TestIntegrationEvent("left alone"), CancellationToken.None);

            // Stands in for an integration event a handler published while the inbox was drained.
            await seeded.GetRequiredService<IOutboxWriter>().PublishMessageAsync(new TestIntegrationEvent("published"), CancellationToken.None);

            var results = await provider.DrainInboxesAsync();

            Assert.Equal(new InboxDrainResult(2, 0), Assert.Single(results, result => result.Key == SeededModule.ModuleName).Value);
            Assert.DoesNotContain(OtherModule.ModuleName, results.Keys);
            Assert.Equal(["first", "second"], seeded.GetRequiredService<Recorder>().Received);

            // The other inbox was not drained, and got the relayed event.
            Assert.Equal(new InboxDrainResult(2, 0), await other.ProcessInboxAsync());
            Assert.Equal(["left alone", "published"], other.GetRequiredService<Recorder>().Received);
        }

        /// <summary>The pump is turned off once per module.</summary>
        [Fact(DisplayName = "WithoutInboxProcessing twice for a module throws")]
        public void WithoutInboxProcessingTwiceThrows()
        {
            var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p => p
                .Host<SeededModule>(h => h.WithoutInboxProcessing().WithoutInboxProcessing())));

            Assert.Contains("call WithoutInboxProcessing or WithInboxProcessing once", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>The host logs, at startup, how it runs each module: one line per module.</summary>
        [Fact(DisplayName = "The host logs how it runs each module")]
        public async Task StartupLogsHowEachModuleRuns()
        {
            await using var provider = await StartAsync(p => p.Host<SeededModule>(h => h.WithoutInboxProcessing()).Host<OtherModule>());

            var lines = provider.GetFakeLogCollector().GetSnapshot()
                .Where(record => record.Level == LogLevel.Information && record.Message.StartsWith("Module ", StringComparison.Ordinal))
                .Select(record => record.Message)
                .ToList();

            Assert.Equal(
                [
                    $"Module {SeededModule.ModuleName}: Host (inbox pump off, drained on request); outbox memory, relayed here; inbox memory",
                    $"Module {OtherModule.ModuleName}: Host (inbox pump on); outbox memory, relayed here; inbox memory",
                ],
                lines);
        }

        /// <summary><c>RunInboxDrainAsync</c> returns 0 when every message is handled.</summary>
        [Fact(DisplayName = "RunInboxDrainAsync returns 0 when every message is handled")]
        public async Task RunInboxDrainAsyncReturnsZeroWhenEveryMessageIsHandled()
        {
            using var host = BuildHost(p => p.Host<SeededModule>(h => h.WithoutInboxProcessing()), "handled");

            Assert.Equal(0, await host.RunInboxDrainAsync());
            Assert.False(host.IsRunning);
        }

        /// <summary><c>RunInboxDrainAsync</c> returns 1 when a message fails.</summary>
        [Fact(DisplayName = "RunInboxDrainAsync returns 1 when a message fails")]
        public async Task RunInboxDrainAsyncReturnsOneWhenAMessageFails()
        {
            using var host = BuildHost(p => p.Host<SeededModule>(h => h.WithoutInboxProcessing()), "handled", "boom");

            Assert.Equal(1, await host.RunInboxDrainAsync());
            Assert.False(host.IsRunning);
        }

        /// <summary><c>RunInboxDrainAsync</c> returns 2 when the host cannot start, and still stops it.</summary>
        [Fact(DisplayName = "RunInboxDrainAsync returns 2 when the host cannot start")]
        public async Task RunInboxDrainAsyncReturnsTwoWhenTheHostCannotStart()
        {
            // A declared module with a durable inbox and an in-memory poison queue fails its startup check.
            using var host = BuildHost(p => p
                .Declare<SeededModule>(m => m.WithDurableInbox(_ => new StandInInbox()))
                .Host<SeededModule>(h => h.WithoutInboxProcessing()));

            Assert.Equal(2, await host.RunInboxDrainAsync());
            Assert.False(host.IsRunning);
        }

        /// <summary>
        /// <c>RunInboxDrainAsync</c> returns 2 when no module is hosted with its pump off: nothing to drain,
        /// e.g. a job written for 0.9 whose module now gets a message pump by default.
        /// </summary>
        [Fact(DisplayName = "RunInboxDrainAsync returns 2 when no Host has its pump off")]
        public async Task RunInboxDrainAsyncReturnsTwoWithoutADrainedHost()
        {
            using var host = BuildHost(p => p.Host<SeededModule>(), "handled");

            Assert.Equal(2, await host.RunInboxDrainAsync());
            Assert.False(host.IsRunning);
            Assert.Contains(
                host.Services.GetFakeLogCollector().GetSnapshot(),
                record => record.Level == LogLevel.Critical && record.Message.Contains("WithoutInboxProcessing", StringComparison.Ordinal));
        }

        private static async Task<ServiceProvider> StartAsync(Action<PolochonBuilder> configure, params string[] seed)
        {
            var provider = BuildServices(configure, seed).BuildServiceProvider();

            // Only the lifecycle service, which initializes the modules: the event bus and inbox
            // processors must not run concurrently with the test.
            await provider.GetServices<IHostedService>().OfType<LifecycleService>().Single().StartAsync(CancellationToken.None);
            return provider;
        }

        private static TestHost BuildHost(Action<PolochonBuilder> configure, params string[] seed)
            => new(BuildServices(configure, seed).BuildServiceProvider());

        private static ServiceCollection BuildServices(Action<PolochonBuilder> configure, string[] seed)
        {
            var services = new ServiceCollection();
            _ = services.AddSingleton(new InboxSeed(seed));
            _ = services.AddPolochon(configure);
            _ = services.AddLogging(logging => logging.AddFakeLogging());
            return services;
        }

        /// <summary>The integration events a <see cref="SeededModule"/> finds in its inbox once initialized.</summary>
        /// <param name="Payloads">The payloads of the events, in order.</param>
        private sealed record InboxSeed(string[] Payloads);

        /// <summary>A module whose inbox holds the <see cref="InboxSeed"/> events once it is initialized.</summary>
        [SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Created by AddPolochon, through dependency injection.")]
        private sealed class SeededModule : ModuleBase
        {
            public const string ModuleName = "seeded";

            private readonly InboxSeed seed;

            public SeededModule(InboxSeed seed)
                : base(ModuleName, [typeof(InboxDrainOnRequestTests).Assembly])
            {
                this.seed = seed;
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
            {
                // Every module scanning this assembly reacts to TestIntegrationEvent through two handlers, each with its recorder.
                _ = services.AddSingleton<Recorder>();
                _ = services.AddSingleton<IntegrationEventToCommandHandlerTests.Recorder>();
            }

            protected override async Task OnInitializedAsync()
            {
                var inbox = GetRequiredService<IInboxWriter>();
                foreach (var payload in seed.Payloads)
                {
                    await inbox.PublishMessageAsync(new TestIntegrationEvent(payload), CancellationToken.None);
                }
            }
        }

        private sealed class OtherModule : ModuleBase
        {
            public const string ModuleName = "other";

            public OtherModule()
                : base(ModuleName, [typeof(InboxDrainOnRequestTests).Assembly])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
            {
                _ = services.AddSingleton<Recorder>();
                _ = services.AddSingleton<IntegrationEventToCommandHandlerTests.Recorder>();
            }
        }

        /// <summary>Stands for a durable inbox: never read in these tests.</summary>
        private sealed class StandInInbox : IInbox
        {
            public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken) => throw new NotSupportedException();

            public MessageValidation Validate(IQueuedMessage message) => throw new NotSupportedException();

            public IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

            public IAsyncEnumerable<IQueuedMessage> ReadAllMessagesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        }

        /// <summary>A minimal host: starts and stops the registered hosted services, in order.</summary>
        private sealed class TestHost(ServiceProvider services) : IHost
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
