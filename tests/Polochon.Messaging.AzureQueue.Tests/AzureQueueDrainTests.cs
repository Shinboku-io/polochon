using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Messaging.AzureQueue.Proxy;
using Polochon.Messaging.AzureQueue.Tests.Testing;
using Polochon.Modules;
using Xunit;

namespace Polochon.Messaging.AzureQueue.Tests
{
    /// <summary>
    /// End to end: a module's inbox drain (<see cref="ModuleBase.ProcessInboxAsync"/>) over an
    /// <see cref="AzureQueueInbox"/>. A valid message whose handler fails stays in the queue and is
    /// never dead-lettered; one whose handler says it is invalid is dead-lettered, then deleted.
    /// </summary>
    public sealed class AzureQueueDrainTests
    {
        private static readonly TimeSpan VisibilityTimeout = TimeSpan.FromSeconds(10);

        private readonly FakeTimeProvider time = new();
        private readonly FakeQueueClientProxyFactory factory;
        private readonly PersistentInboxOptions options = new()
        {
            QueueEndpoint = "https://fake.queue.core.windows.net",
            InboxQueueName = "drain-inbox",
            PoisonQueueName = "drain-errors",
            VisibilityTimeout = VisibilityTimeout,
        };

        /// <summary>Creates the test's fake queues, on a fake clock.</summary>
        public AzureQueueDrainTests()
        {
            factory = new FakeQueueClientProxyFactory(time);
        }

        /// <summary>
        /// A valid message whose handler always throws, drained 10 times: still in the queue,
        /// nothing in the error queue, and each drain reports the failure.
        /// </summary>
        [Fact(DisplayName = "A valid message whose handler always throws stays in the queue after 10 drains, and each drain reports it")]
        public async Task FailingValidMessageStaysAndIsReported()
        {
            await using var provider = BuildServices();
            var module = await StartModuleAsync(provider);
            await module.GetRequiredService<IInboxWriter>().PublishMessageAsync(new DrainEvent(DrainEvent.Fails), CancellationToken.None);

            for (var drain = 1; drain <= 10; drain++)
            {
                var result = await module.ProcessInboxAsync();

                Assert.Equal(1, result.Failed);
                Assert.Equal(0, result.DeadLettered);
                Assert.IsType<InvalidOperationException>(result.Error);
                time.Advance(options.RetryDelay);
            }

            Assert.Equal([10L], factory.GetProxy(options.InboxQueueName!).DequeueCounts);
            Assert.Empty(factory.GetProxy(options.PoisonQueueName!).SentMessages);
        }

        /// <summary>A handler throwing <see cref="PoisonMessageException"/> gets the message dead-lettered, then deleted.</summary>
        [Fact(DisplayName = "A message whose handler throws PoisonMessageException is dead-lettered, then deleted")]
        public async Task PoisonMessageIsDeadLetteredThenDeleted()
        {
            await using var provider = BuildServices();
            var module = await StartModuleAsync(provider);
            await module.GetRequiredService<IInboxWriter>().PublishMessageAsync(new DrainEvent(DrainEvent.Poison), CancellationToken.None);
            await module.GetRequiredService<IInboxWriter>().PublishMessageAsync(new DrainEvent("fine"), CancellationToken.None);

            var result = await module.ProcessInboxAsync();

            Assert.Equal(new Polochon.Messaging.InboxDrainResult(2, 1) { DeadLettered = 1 }, result);
            Assert.Null(result.Error);
            Assert.Empty(factory.GetProxy(options.InboxQueueName!).Remaining);
            var error = Assert.Single(factory.GetProxy(options.PoisonQueueName!).SentMessages);
            Assert.Contains(DrainEvent.Poison, error, StringComparison.Ordinal);
            Assert.Equal(["fine"], module.GetRequiredService<DrainRecorder>().Handled);
        }

        /// <summary>A poison message whose error-queue write fails stays in the queue, and the drain reports the failure.</summary>
        [Fact(DisplayName = "A poison message stays in the queue when the error queue fails, and the drain reports it")]
        public async Task PoisonMessageStaysWhenErrorQueueFails()
        {
            await using var provider = BuildServices();
            var module = await StartModuleAsync(provider);
            await module.GetRequiredService<IInboxWriter>().PublishMessageAsync(new DrainEvent(DrainEvent.Poison), CancellationToken.None);
            factory.GetProxy(options.PoisonQueueName!).SendFailure = new InvalidOperationException("Error queue down.");

            var result = await module.ProcessInboxAsync();

            Assert.Equal("Error queue down.", result.Error?.Message);
            Assert.Equal(0, result.DeadLettered);
            Assert.Single(factory.GetProxy(options.InboxQueueName!).Remaining);
        }

        /// <summary>A failing message does not hold back the messages after it.</summary>
        [Fact(DisplayName = "A failing message does not hold back the messages after it")]
        public async Task FailingMessageDoesNotHoldBackOthers()
        {
            await using var provider = BuildServices();
            var module = await StartModuleAsync(provider);
            await module.GetRequiredService<IInboxWriter>().PublishMessageAsync(new DrainEvent(DrainEvent.Fails), CancellationToken.None);
            await module.GetRequiredService<IInboxWriter>().PublishMessageAsync(new DrainEvent("after"), CancellationToken.None);

            var result = await module.ProcessInboxAsync();

            Assert.Equal(new Polochon.Messaging.InboxDrainResult(2, 1) { Error = result.Error }, result);
            Assert.NotNull(result.Error);
            Assert.Equal(["after"], module.GetRequiredService<DrainRecorder>().Handled);
            Assert.Single(factory.GetProxy(options.InboxQueueName!).Remaining);
        }

        private static async Task<DrainModule> StartModuleAsync(ServiceProvider provider)
        {
            var module = provider.GetServices<IModularModule>().OfType<DrainModule>().Single();
            await module.InitializeAsync();
            return module;
        }

        private ServiceProvider BuildServices()
        {
            var services = new ServiceCollection();
            _ = services.AddLogging();
            _ = services.AddPolochon(p => p.Host<DrainModule>(h => h
                .WithAzureQueueInbox(options)
                .ConfigureModule((moduleServices, _, _) =>
                {
                    moduleServices.RemoveAll<IQueueClientProxyFactory>();
                    _ = moduleServices.AddSingleton<IQueueClientProxyFactory>(factory);
                    _ = moduleServices.AddSingleton<TimeProvider>(time);
                    _ = moduleServices.AddSingleton<DrainRecorder>();
                })));

            return services.BuildServiceProvider();
        }

        /// <summary>The integration event drained: its <see cref="Behavior"/> says how its handler reacts.</summary>
        public sealed record DrainEvent : IIntegrationEvent
        {
            /// <summary>Makes the handler fail as a bug would.</summary>
            public const string Fails = "fails";

            /// <summary>Makes the handler reject the message as invalid.</summary>
            public const string Poison = "poison";

            /// <summary>Creates the event.</summary>
            public DrainEvent(string behavior)
            {
                Behavior = behavior;
            }

            /// <summary>How the handler reacts: <see cref="Fails"/>, <see cref="Poison"/>, or anything else to succeed.</summary>
            public string Behavior { get; init; }

            /// <inheritdoc/>
            public Guid Id { get; init; } = Guid.NewGuid();

            /// <inheritdoc/>
            public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
        }

        /// <summary>Records the events handled successfully.</summary>
        public sealed class DrainRecorder
        {
            /// <summary>The behaviors of the events handled, in order.</summary>
            public List<string> Handled { get; } = [];
        }

        /// <summary>Handles <see cref="DrainEvent"/> as its behavior says.</summary>
        public sealed class DrainEventHandler : INotificationHandler<DrainEvent>
        {
            private readonly DrainRecorder recorder;

            /// <summary>Creates the handler.</summary>
            public DrainEventHandler(DrainRecorder recorder)
            {
                this.recorder = recorder;
            }

            /// <inheritdoc/>
            public ValueTask Handle(DrainEvent notification, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(notification);

                switch (notification.Behavior)
                {
                    case DrainEvent.Fails:
                        throw new InvalidOperationException("Downstream unavailable.");
                    case DrainEvent.Poison:
                        throw new PoisonMessageException("Quantity must be positive.");
                    default:
                        recorder.Handled.Add(notification.Behavior);
                        return ValueTask.CompletedTask;
                }
            }
        }

        private sealed class DrainModule : ModuleBase
        {
            public DrainModule()
                : base("azure-drain", [typeof(DrainModule).Assembly])
            {
            }
        }
    }
}
