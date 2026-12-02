using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Domain;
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
    /// Tests that <see cref="EventBus.RelayPendingMessagesAsync"/> settles every message it reads
    /// from an outbox: completed once delivered to every destination, abandoned - with the
    /// delivery failure - otherwise.
    /// </summary>
    public sealed class EventBusSettlementTests
    {
        /// <summary>A message delivered to every destination is completed, not abandoned.</summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync completes a message delivered to every destination")]
        public async Task CompletesDeliveredMessage()
        {
            await using var provider = await StartAsync(failingDestination: false);
            var source = provider.GetServices<IModularModule>().OfType<SourceModule>().Single();
            var destination = provider.GetServices<IModularModule>().OfType<DestinationModule>().Single();
            var outbox = source.GetRequiredService<ScriptedOutbox>();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("delivered"), CancellationToken.None);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.Equal(["delivered"], outbox.Completed.Select(Payload));
            Assert.Empty(outbox.Abandoned);
            _ = await destination.ProcessInboxAsync();
            Assert.Equal(["delivered"], destination.GetRequiredService<Recorder>().Received);
        }

        /// <summary>
        /// A message one destination failed to receive is abandoned with that failure - for a
        /// durable outbox to retry - while the other destinations still receive it.
        /// </summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync abandons a message a destination failed to receive")]
        public async Task AbandonsMessageOnDeliveryFailure()
        {
            await using var provider = await StartAsync(failingDestination: true);
            var source = provider.GetServices<IModularModule>().OfType<SourceModule>().Single();
            var destination = provider.GetServices<IModularModule>().OfType<DestinationModule>().Single();
            var outbox = source.GetRequiredService<ScriptedOutbox>();
            await outbox.PublishMessageAsync(new TestIntegrationEvent("partly-delivered"), CancellationToken.None);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.Empty(outbox.Completed);
            var (message, exception) = Assert.Single(outbox.Abandoned);
            Assert.Equal("partly-delivered", Payload(message));
            Assert.Equal(FailingInboxWriter.Failure, exception.Message);
            _ = await destination.ProcessInboxAsync();
            Assert.Equal(["partly-delivered"], destination.GetRequiredService<Recorder>().Received);
        }

        private static string Payload(OutboxMessage message) => ((TestIntegrationEvent)message.Message).Payload;

        private static async Task<ServiceProvider> StartAsync(bool failingDestination)
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon();
            _ = services.AddModule<SourceModule>();
            _ = services.AddModule<DestinationModule>();
            if (failingDestination)
            {
                _ = services.AddModule<FailingDestinationModule>();
            }

            var provider = services.BuildServiceProvider();
            foreach (var module in provider.GetServices<IModularModule>())
            {
                await module.InitializeAsync();
            }

            return provider;
        }

        private static void AddRecorders(IServiceCollection services)
        {
            // Every module scanning this assembly reacts to TestIntegrationEvent through the
            // handlers declared in InboxProcessorTests and IntegrationEventToCommandHandlerTests.
            services.AddSingleton<Recorder>();
            services.AddSingleton<IntegrationEventToCommandHandlerTests.Recorder>();
        }

        /// <summary>An outbox recording how each message read from it was settled.</summary>
        private sealed class ScriptedOutbox : IOutbox
        {
            private readonly Queue<OutboxMessage> pending = new();

            public List<OutboxMessage> Completed { get; } = [];

            public List<(OutboxMessage Message, Exception Exception)> Abandoned { get; } = [];

            public ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
            {
                pending.Enqueue(new OutboxMessage(Guid.NewGuid(), message, 1));
                return ValueTask.CompletedTask;
            }

            public async IAsyncEnumerable<OutboxMessage> ReadPendingMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
            {
                while (pending.TryDequeue(out var message))
                {
                    yield return message;
                }

                await Task.CompletedTask;
            }

            public ValueTask CompleteAsync(OutboxMessage message, CancellationToken cancellationToken)
            {
                Completed.Add(message);
                return ValueTask.CompletedTask;
            }

            public ValueTask AbandonAsync(OutboxMessage message, Exception exception, CancellationToken cancellationToken)
            {
                Abandoned.Add((message, exception));
                return ValueTask.CompletedTask;
            }
        }

        /// <summary>An inbox that refuses every delivery.</summary>
        private sealed class FailingInboxWriter : IInboxWriter
        {
            public const string Failure = "Inbox unavailable (test).";

            public ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
                => throw new InvalidOperationException(Failure);
        }

        private sealed class SourceModule : ModuleBase
        {
            public SourceModule()
                : base("source", [typeof(EventBusSettlementTests).Assembly])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
            {
                AddRecorders(services);
                services.AddSingleton<ScriptedOutbox>();
                services.AddSingleton<IOutboxReader>(sp => sp.GetRequiredService<ScriptedOutbox>());
            }
        }

        private sealed class DestinationModule : ModuleBase
        {
            public DestinationModule()
                : base("destination", [typeof(EventBusSettlementTests).Assembly])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services) => AddRecorders(services);
        }

        private sealed class FailingDestinationModule : ModuleBase
        {
            public FailingDestinationModule()
                : base("failing-destination", [typeof(EventBusSettlementTests).Assembly])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
            {
                AddRecorders(services);
                services.AddSingleton<IInboxWriter, FailingInboxWriter>();
            }
        }
    }
}
