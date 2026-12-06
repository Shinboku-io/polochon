using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
    /// from an outbox: completed once every destination has it; otherwise given back, for the
    /// destinations that did not get it only - after 5 minutes when an inbox cannot store it
    /// (check 2), after 30 seconds when writing to an inbox failed.
    /// </summary>
    public sealed class EventBusSettlementTests
    {
        /// <summary>A message delivered to every destination is completed.</summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync completes a message delivered to every destination")]
        public async Task CompletesDeliveredMessage()
        {
            await using var provider = await StartAsync();
            var (outbox, destination) = Modules(provider);
            await outbox.PublishMessageAsync(new TestIntegrationEvent("delivered"), CancellationToken.None);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.Equal(["delivered"], outbox.Completed.Select(Payload));
            Assert.Empty(outbox.Retried);
            _ = await destination.ProcessInboxAsync();
            Assert.Equal(["delivered"], destination.GetRequiredService<Recorder>().Received);
        }

        /// <summary>
        /// A message one inbox failed to receive is given back for that module only, after the
        /// delivery-failure delay, while the other destinations still receive it.
        /// </summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync retries a failed delivery for that module only, after 30 seconds")]
        public async Task RetriesFailedDeliveryForThatModuleOnly()
        {
            await using var provider = await StartAsync(p => p.Host<FailingDestinationModule>());
            var (outbox, destination) = Modules(provider);
            await outbox.PublishMessageAsync(new TestIntegrationEvent("partly-delivered"), CancellationToken.None);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.Empty(outbox.Completed);
            var retried = Assert.Single(outbox.Retried);
            Assert.Equal("partly-delivered", Payload(retried.Message));
            Assert.Equal(TimeSpan.FromSeconds(30), retried.Delay);
            Assert.Equal(["failing-destination"], retried.Remaining);
            _ = await destination.ProcessInboxAsync();
            Assert.Equal(["partly-delivered"], destination.GetRequiredService<Recorder>().Received);
        }

        /// <summary>A message an inbox cannot store (check 2) is given back for that module only, after 5 minutes, without being written to it.</summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync retries a message invalid for an inbox for that module only, after 5 minutes")]
        public async Task RetriesMessageInvalidForAnInbox()
        {
            await using var provider = await StartAsync(p => p.Host<RejectingDestinationModule>());
            var (outbox, destination) = Modules(provider);
            await outbox.PublishMessageAsync(new TestIntegrationEvent("not-for-everyone"), CancellationToken.None);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            var retried = Assert.Single(outbox.Retried);
            Assert.Equal(TimeSpan.FromMinutes(5), retried.Delay);
            Assert.Equal(["rejecting-destination"], retried.Remaining);
            _ = await destination.ProcessInboxAsync();
            Assert.Equal(["not-for-everyone"], destination.GetRequiredService<Recorder>().Received);
        }

        /// <summary>With both kinds of failure, the message is retried after the shorter delay, for both modules.</summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync retries after the shorter delay when both kinds of failure happen")]
        public async Task RetriesAfterTheShorterDelay()
        {
            await using var provider = await StartAsync(p => p.Host<FailingDestinationModule>(), p => p.Host<RejectingDestinationModule>());
            var (outbox, _) = Modules(provider);
            await outbox.PublishMessageAsync(new TestIntegrationEvent("both"), CancellationToken.None);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            var retried = Assert.Single(outbox.Retried);
            Assert.Equal(TimeSpan.FromSeconds(30), retried.Delay);
            Assert.Equal(["failing-destination", "rejecting-destination"], retried.Remaining.Order());
        }

        /// <summary>A retried message goes only to the modules still to deliver to, not again to those that have it.</summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync delivers a retried message only to its remaining destinations")]
        public async Task DeliversRetriedMessageToRemainingDestinationsOnly()
        {
            await using var provider = await StartAsync(p => p.Host<OtherDestinationModule>());
            var (outbox, destination) = Modules(provider);
            var other = provider.GetServices<IModularModule>().OfType<OtherDestinationModule>().Single();
            outbox.EnqueueRetried(new TestIntegrationEvent("second-try"), ["other-destination"]);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.Single(outbox.Completed);
            _ = await destination.ProcessInboxAsync();
            _ = await other.ProcessInboxAsync();
            Assert.Empty(destination.GetRequiredService<Recorder>().Received);
            Assert.Equal(["second-try"], other.GetRequiredService<Recorder>().Received);
        }

        /// <summary>
        /// A remaining destination this process does not register is kept, never dropped (#39):
        /// another process relaying the same durable outbox may register it.
        /// </summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync keeps a remaining destination this process does not register, after 5 minutes")]
        public async Task KeepsDestinationNotRegisteredHere()
        {
            await using var provider = await StartAsync();
            var (outbox, destination) = Modules(provider);
            outbox.EnqueueRetried(new TestIntegrationEvent("owed"), ["elsewhere-module"]);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.Empty(outbox.Completed);
            var retried = Assert.Single(outbox.Retried);
            Assert.Equal(TimeSpan.FromMinutes(5), retried.Delay);
            Assert.Equal(["elsewhere-module"], retried.Remaining);
            _ = await destination.ProcessInboxAsync();
            Assert.Empty(destination.GetRequiredService<Recorder>().Received);
        }

        /// <summary>
        /// The reachable remaining destinations still get the message; it is given back only for
        /// the one this process does not register.
        /// </summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync delivers to the reachable remaining destinations and keeps the others")]
        public async Task DeliversReachableAndKeepsUnreachable()
        {
            await using var provider = await StartAsync();
            var (outbox, destination) = Modules(provider);
            outbox.EnqueueRetried(new TestIntegrationEvent("half-owed"), ["destination", "elsewhere-module"]);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            var retried = Assert.Single(outbox.Retried);
            Assert.Equal(["elsewhere-module"], retried.Remaining);
            _ = await destination.ProcessInboxAsync();
            Assert.Equal(["half-owed"], destination.GetRequiredService<Recorder>().Received);
        }

        /// <summary>
        /// A remaining destination registered here without a handler for the event (e.g. a facade
        /// from an older build) is kept too: the process hosting it may handle it.
        /// </summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync keeps a remaining destination that does not handle the event in this process")]
        public async Task KeepsDestinationNotHandlingTheEventHere()
        {
            await using var provider = await StartAsync(p => p.Host<DeafDestinationModule>());
            var (outbox, _) = Modules(provider);
            outbox.EnqueueRetried(new TestIntegrationEvent("unheard"), ["deaf-destination"]);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.Empty(outbox.Completed);
            Assert.Equal(["deaf-destination"], Assert.Single(outbox.Retried).Remaining);
        }

        /// <summary>
        /// The shortest delay wins when an unreachable destination and a failed delivery are both
        /// retried.
        /// </summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync retries an unreachable destination with a failed one after the shorter delay")]
        public async Task RetriesUnreachableAndFailedAfterTheShorterDelay()
        {
            await using var provider = await StartAsync(p => p.Host<FailingDestinationModule>());
            var (outbox, _) = Modules(provider);
            outbox.EnqueueRetried(new TestIntegrationEvent("both"), ["failing-destination", "elsewhere-module"]);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            var retried = Assert.Single(outbox.Retried);
            Assert.Equal(TimeSpan.FromSeconds(30), retried.Delay);
            Assert.Equal(["elsewhere-module", "failing-destination"], retried.Remaining.Order());
        }

        /// <summary>
        /// Past <see cref="EventBusOptions.MaxDeliveryAttempts"/>, a message some modules still did
        /// not get is moved to the outbox's error queue with those modules, not retried again.
        /// </summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync dead-letters a message past MaxDeliveryAttempts, with its remaining destinations")]
        public async Task DeadLettersPastMaxDeliveryAttempts()
        {
            await using var provider = await StartAsync(p => p.Host<FailingDestinationModule>(), MaxDeliveryAttempts(3));
            var (outbox, destination) = Modules(provider);
            outbox.EnqueueRetried(new TestIntegrationEvent("given-up"), ["destination", "failing-destination", "elsewhere-module"], attempt: 3);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.Empty(outbox.Completed);
            Assert.Empty(outbox.Retried);
            var deadLettered = Assert.Single(outbox.DeadLettered);
            Assert.Equal(["elsewhere-module", "failing-destination"], deadLettered.Remaining.Order());
            Assert.Contains("MaxDeliveryAttempts", deadLettered.Reason.Message, StringComparison.Ordinal);
            _ = await destination.ProcessInboxAsync();
            Assert.Equal(["given-up"], destination.GetRequiredService<Recorder>().Received);
        }

        /// <summary>Below <see cref="EventBusOptions.MaxDeliveryAttempts"/>, a failed message is retried as usual.</summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync retries a message below MaxDeliveryAttempts")]
        public async Task RetriesBelowMaxDeliveryAttempts()
        {
            await using var provider = await StartAsync(p => p.Host<FailingDestinationModule>(), MaxDeliveryAttempts(3));
            var (outbox, _) = Modules(provider);
            outbox.EnqueueRetried(new TestIntegrationEvent("again"), ["failing-destination"], attempt: 2);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.Empty(outbox.DeadLettered);
            Assert.Equal(["failing-destination"], Assert.Single(outbox.Retried).Remaining);
        }

        /// <summary>
        /// A queued message that is not an integration event has no route on the bus: it is moved
        /// to the outbox's error queue with a reason naming its kind, never delivered nor dropped.
        /// </summary>
        [Fact(DisplayName = "RelayPendingMessagesAsync moves a queued message that is not an integration event to the outbox error queue")]
        public async Task DeadLettersOtherKindOfMessage()
        {
            await using var provider = await StartAsync();
            var (outbox, destination) = Modules(provider);
            await outbox.PublishMessageAsync(new OtherKindOfMessage("no-route"), CancellationToken.None);

            await provider.GetRequiredService<EventBus>().RelayPendingMessagesAsync();

            Assert.Empty(outbox.Completed);
            Assert.Empty(outbox.Retried);
            var deadLettered = Assert.Single(outbox.DeadLettered);
            Assert.IsType<OtherKindOfMessage>(deadLettered.Message.Message);
            Assert.Empty(deadLettered.Remaining);
            Assert.Contains("No route for queued messages of kind", deadLettered.Reason.Message, StringComparison.Ordinal);
            Assert.Contains(typeof(OtherKindOfMessage).FullName!, deadLettered.Reason.Message, StringComparison.Ordinal);
            Assert.Equal(new InboxDrainResult(0, 0), await destination.ProcessInboxAsync());
        }

        /// <summary>Invalid bus options are refused.</summary>
        [Fact(DisplayName = "Invalid event bus options are rejected")]
        public void InvalidOptionsAreRejected()
        {
            var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<EventBus>.Instance;

            _ = Assert.Throws<ArgumentOutOfRangeException>(() => new EventBus([], new EventBusOptions { InvalidForInboxRetryDelay = TimeSpan.Zero }, logger));
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => new EventBus([], new EventBusOptions { DeliveryFailureRetryDelay = TimeSpan.Zero }, logger));
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => new EventBus([], new EventBusOptions { UnreachableDestinationRetryDelay = TimeSpan.Zero }, logger));
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => new EventBus([], new EventBusOptions { MaxDeliveryAttempts = 0 }, logger));
        }

        private static Action<PolochonBuilder> MaxDeliveryAttempts(int attempts)
            => polochon => polochon.Services.Replace(ServiceDescriptor.Singleton(new EventBusOptions { MaxDeliveryAttempts = attempts }));

        private static (ScriptedOutbox Outbox, DestinationModule Destination) Modules(ServiceProvider provider)
        {
            var modules = provider.GetServices<IModularModule>().ToList();
            return (modules.OfType<SourceModule>().Single().GetRequiredService<ScriptedOutbox>(), modules.OfType<DestinationModule>().Single());
        }

        private static string Payload(OutboxMessage message) => ((TestIntegrationEvent)message.Message).Payload;

        private static async Task<ServiceProvider> StartAsync(params Action<PolochonBuilder>[] extraModules)
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p =>
            {
                _ = p.Host<SourceModule>().Host<DestinationModule>();
                foreach (var addModule in extraModules)
                {
                    addModule(p);
                }
            });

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

        /// <summary>A queued message of another kind than an integration event.</summary>
        private sealed record OtherKindOfMessage(string Payload) : IQueuedMessage;

        /// <summary>An outbox recording how each message read from it was settled.</summary>
        private sealed class ScriptedOutbox : IOutbox
        {
            private readonly Queue<OutboxMessage> pending = new();

            public List<OutboxMessage> Completed { get; } = [];

            public List<(OutboxMessage Message, TimeSpan Delay, IReadOnlyCollection<string> Remaining)> Retried { get; } = [];

            public List<(OutboxMessage Message, IReadOnlyCollection<string> Remaining, Exception Reason)> DeadLettered { get; } = [];

            public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken)
            {
                pending.Enqueue(new OutboxMessage(Guid.NewGuid(), message, 1));
                return ValueTask.CompletedTask;
            }

            public void EnqueueRetried(IIntegrationEvent message, IReadOnlyCollection<string> destinations, int attempt = 2)
                => pending.Enqueue(new OutboxMessage(Guid.NewGuid(), message, attempt, destinations));

            public ValueTask DeadLetterAsync(OutboxMessage message, IReadOnlyCollection<string> remainingDestinations, Exception reason, CancellationToken cancellationToken)
            {
                DeadLettered.Add((message, remainingDestinations, reason));
                return ValueTask.CompletedTask;
            }

            public MessageValidation Validate(IQueuedMessage message) => MessageValidation.Valid;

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

            public ValueTask RetryLaterAsync(OutboxMessage message, TimeSpan delay, IReadOnlyCollection<string> remainingDestinations, CancellationToken cancellationToken)
            {
                Retried.Add((message, delay, remainingDestinations));
                return ValueTask.CompletedTask;
            }
        }

        /// <summary>An inbox that refuses every delivery.</summary>
        private sealed class FailingInboxWriter : IInboxWriter
        {
            public const string Failure = "Inbox unavailable (test).";

            public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken)
                => throw new InvalidOperationException(Failure);

            public MessageValidation Validate(IQueuedMessage message) => MessageValidation.Valid;
        }

        /// <summary>An inbox that cannot store any event (check 2); it must never be written to.</summary>
        private sealed class RejectingInboxWriter : IInboxWriter
        {
            public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken)
                => throw new InvalidOperationException("A message invalid for this inbox was written to it.");

            public MessageValidation Validate(IQueuedMessage message)
                => MessageValidation.Invalid("Older version of the event type.", ["$.Payload"]);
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

        private sealed class OtherDestinationModule : ModuleBase
        {
            public OtherDestinationModule()
                : base("other-destination", [typeof(EventBusSettlementTests).Assembly])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services) => AddRecorders(services);
        }

        /// <summary>A module registered here, without any handler: it handles no event in this process.</summary>
        private sealed class DeafDestinationModule : ModuleBase
        {
            public DeafDestinationModule()
                : base("deaf-destination", [])
            {
            }
        }

        private sealed class RejectingDestinationModule : ModuleBase
        {
            public RejectingDestinationModule()
                : base("rejecting-destination", [typeof(EventBusSettlementTests).Assembly])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
            {
                AddRecorders(services);
                services.AddSingleton<IInboxWriter, RejectingInboxWriter>();
            }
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
