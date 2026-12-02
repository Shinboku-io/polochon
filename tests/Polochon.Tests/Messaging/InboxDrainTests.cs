using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Results;
using Polochon.Abstractions.Modules;
using Polochon.Messaging;
using Polochon.Modules;
using Polochon.Tests.Domain;
using Xunit;
using Recorder = Polochon.Tests.Messaging.InboxProcessorTests.Recorder;

namespace Polochon.Tests.Messaging
{
    /// <summary>
    /// Tests for the on-demand inbox drain: <see cref="ModuleBase.ProcessInboxAsync"/>,
    /// <see cref="EventBus.RelayPendingMessagesAsync"/> and the host-level
    /// <see cref="Polochon.Messaging.ServiceRegister.DrainInboxAsync{TModule}(IServiceProvider, CancellationToken)"/>. Reuses the event-to-command handlers
    /// declared in <see cref="InboxProcessorTests"/>, picked up by every module scanning this assembly.
    /// </summary>
    public sealed class InboxDrainTests
    {
        /// <summary>Drains everything in the inbox in one call, and reports the count.</summary>
        [Fact(DisplayName = "ProcessInboxAsync handles every message in the inbox and reports them")]
        public async Task ProcessInboxAsyncHandlesEveryMessage()
        {
            await using var module = new DrainModule();
            await module.InitializeAsync();
            var inbox = module.GetRequiredService<IInboxWriter>();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("first"), CancellationToken.None);
            await inbox.PublishMessageAsync(new TestIntegrationEvent("second"), CancellationToken.None);

            var result = await module.ProcessInboxAsync();

            Assert.Equal(new InboxDrainResult(2, 0), result);
            Assert.Equal(2, result.Succeeded);
            Assert.Equal(["first", "second"], module.GetRequiredService<Recorder>().Received);
            Assert.Equal(new InboxDrainResult(0, 0), await module.ProcessInboxAsync());
        }

        /// <summary>
        /// A valid message whose handling fails is neither dead-lettered nor removed: it stays in
        /// the inbox for the next drain, the drain goes on with the next message, and the result
        /// reports the failure.
        /// </summary>
        [Fact(DisplayName = "ProcessInboxAsync keeps a failing valid message in the inbox, reports it, and goes on")]
        public async Task ProcessInboxAsyncKeepsFailingValidMessage()
        {
            await using var module = new DrainModule();
            await module.InitializeAsync();
            var inbox = module.GetRequiredService<IInboxWriter>();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("boom"), CancellationToken.None);
            await inbox.PublishMessageAsync(new TestIntegrationEvent("after"), CancellationToken.None);

            var first = await module.ProcessInboxAsync();

            Assert.Equal(2, first.Processed);
            Assert.Equal(1, first.Failed);
            Assert.Equal(0, first.DeadLettered);
            Assert.IsType<IntegrationEventHandlingException>(first.Error);
            Assert.Equal(["after"], module.GetRequiredService<Recorder>().Received);
            Assert.Empty(((MemoryErrorQueue)module.GetRequiredService<IErrorQueue>()).Failures);

            // Still there, retried by every later drain, never dead-lettered.
            for (var drain = 2; drain <= 10; drain++)
            {
                var again = await module.ProcessInboxAsync();
                Assert.Equal(new InboxDrainResult(1, 1) { Error = again.Error }, again);
                Assert.NotNull(again.Error);
            }

            Assert.Empty(((MemoryErrorQueue)module.GetRequiredService<IErrorQueue>()).Failures);
        }

        /// <summary>A message whose mapped command fails validation is invalid: moved to the error queue, then removed.</summary>
        [Fact(DisplayName = "ProcessInboxAsync dead-letters a message whose command fails validation")]
        public async Task ProcessInboxAsyncDeadLettersValidationFailure()
        {
            await using var module = new DrainModule();
            await module.InitializeAsync();
            var inbox = module.GetRequiredService<IInboxWriter>();
            await inbox.PublishMessageAsync(new TestIntegrationEvent(RejectingValidator.Invalid), CancellationToken.None);
            await inbox.PublishMessageAsync(new TestIntegrationEvent("after"), CancellationToken.None);

            var result = await module.ProcessInboxAsync();

            Assert.Equal(new InboxDrainResult(2, 1) { DeadLettered = 1 }, result);
            var failure = Assert.Single(((MemoryErrorQueue)module.GetRequiredService<IErrorQueue>()).Failures);
            Assert.Equal(RejectingValidator.Invalid, Assert.IsType<TestIntegrationEvent>(failure.Message).Payload);
            Assert.True(Assert.IsType<IntegrationEventHandlingException>(failure.Exception).IsPoison);
            Assert.Equal(new InboxDrainResult(0, 0), await module.ProcessInboxAsync());
        }

        /// <summary>Several valid messages failing in a row point to a shared dependency being down: the drain stops.</summary>
        [Fact(DisplayName = "ProcessInboxAsync stops after three failing messages in a row")]
        public async Task ProcessInboxAsyncStopsAfterConsecutiveFailures()
        {
            await using var module = new DrainModule();
            await module.InitializeAsync();
            var inbox = module.GetRequiredService<IInboxWriter>();
            foreach (var payload in new[] { "boom", "boom", "boom", "boom", "after" })
            {
                await inbox.PublishMessageAsync(new TestIntegrationEvent(payload), CancellationToken.None);
            }

            var result = await module.ProcessInboxAsync();

            Assert.Equal(new InboxDrainResult(3, 3) { Error = result.Error }, result);
            Assert.NotNull(result.Error);
            Assert.Empty(module.GetRequiredService<Recorder>().Received);
        }

        /// <summary>A success between failures resets the count: isolated failures never stop the drain.</summary>
        [Fact(DisplayName = "ProcessInboxAsync goes on past isolated failures")]
        public async Task ProcessInboxAsyncGoesOnPastIsolatedFailures()
        {
            await using var module = new DrainModule();
            await module.InitializeAsync();
            var inbox = module.GetRequiredService<IInboxWriter>();
            foreach (var payload in new[] { "boom", "boom", "ok-1", "boom", "boom", "ok-2" })
            {
                await inbox.PublishMessageAsync(new TestIntegrationEvent(payload), CancellationToken.None);
            }

            var result = await module.ProcessInboxAsync();

            Assert.Equal(6, result.Processed);
            Assert.Equal(4, result.Failed);
            Assert.Equal(["ok-1", "ok-2"], module.GetRequiredService<Recorder>().Received);
        }

        /// <summary>When the error queue fails, an invalid message stays in the inbox and the drain reports why.</summary>
        [Fact(DisplayName = "ProcessInboxAsync keeps an invalid message when the error queue fails")]
        public async Task ProcessInboxAsyncKeepsInvalidMessageWhenErrorQueueFails()
        {
            await using var module = new DrainModule(failingErrorQueue: true);
            await module.InitializeAsync();
            await module.GetRequiredService<IInboxWriter>().PublishMessageAsync(new TestIntegrationEvent(RejectingValidator.Invalid), CancellationToken.None);

            var result = await module.ProcessInboxAsync();

            Assert.Equal(FailingErrorQueue.Message, result.Error?.Message);
            Assert.Equal(0, result.DeadLettered);

            var retried = await module.ProcessInboxAsync();
            Assert.Equal(1, retried.Processed);
            Assert.NotNull(retried.Error);
        }

        /// <summary>
        /// An inbox implementing only <see cref="IInboxReader"/> (it removes a message as it reads
        /// it) gets a failing valid message written back, so it is retried rather than lost.
        /// </summary>
        [Fact(DisplayName = "ProcessInboxAsync writes a failing message back into an inbox that only implements IInboxReader")]
        public async Task ProcessInboxAsyncWritesBackIntoReaderOnlyInbox()
        {
            await using var module = new DrainModule(readerOnlyInbox: true);
            await module.InitializeAsync();
            var inbox = (ReaderOnlyInbox)module.GetRequiredService<IInbox>();
            await inbox.PublishMessageAsync(new TestIntegrationEvent("boom"), CancellationToken.None);

            var result = await module.ProcessInboxAsync();

            Assert.NotNull(result.Error);
            Assert.Equal(["boom"], inbox.Pending.Select(x => ((TestIntegrationEvent)x).Payload));
            Assert.Empty(((MemoryErrorQueue)module.GetRequiredService<IErrorQueue>()).Failures);
        }

        /// <summary>The in-memory inbox publishes its backlog as gauges, so a stuck message can be noticed.</summary>
        [Fact(DisplayName = "The in-memory inbox publishes its backlog as gauges")]
        public async Task MemoryInboxPublishesGauges()
        {
            using var telemetry = new TestModuleTelemetry("inbox-gauges");
            var inbox = new MemoryInbox(new FailingErrorQueue(), telemetry);
            await inbox.PublishMessageAsync(new TestIntegrationEvent("stuck"), CancellationToken.None);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await foreach (var received in inbox.ReceiveMessagesAsync(CancellationToken.None))
                {
                    await received.AbandonAsync(new InvalidOperationException("failed"), CancellationToken.None);
                }
            }

            var measurements = telemetry.Collect();

            Assert.Equal(1, measurements[MemoryQueue<object>.PendingMetric]);
            Assert.Equal(4, measurements[MemoryQueue<object>.MaxAttemptMetric]);
        }

        /// <summary>The module's container only exists once initialized.</summary>
        [Fact(DisplayName = "ProcessInboxAsync on a module not initialized throws")]
        public async Task ProcessInboxAsyncBeforeInitializationThrows()
        {
            await using var module = new DrainModule();

            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => module.ProcessInboxAsync());
        }

        /// <summary>
        /// The host-level drain handles the module's inbox, then relays what sits in the outboxes
        /// to the other modules' inboxes, without waiting for the bus clock.
        /// </summary>
        [Fact(DisplayName = "DrainInboxAsync drains the module's inbox then relays pending outbox messages")]
        public async Task DrainInboxAsyncDrainsThenRelays()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon();
            _ = services.AddModule<DrainModule>();
            _ = services.AddModule<OtherModule>();
            await using var provider = services.BuildServiceProvider();
            var modules = provider.GetServices<IModularModule>().ToArray();
            foreach (var module in modules)
            {
                await module.InitializeAsync();
            }

            var drained = modules.OfType<DrainModule>().Single();
            var other = modules.OfType<OtherModule>().Single();
            await drained.GetRequiredService<IInboxWriter>().PublishMessageAsync(new TestIntegrationEvent("to-drain"), CancellationToken.None);

            // Stands in for an integration event a handler published while the inbox was drained.
            await drained.GetRequiredService<IOutboxWriter>().PublishMessageAsync(new TestIntegrationEvent("published"), CancellationToken.None);

            var result = await provider.DrainInboxAsync<DrainModule>();

            Assert.Equal(new InboxDrainResult(1, 0), result);
            Assert.Equal(["to-drain"], drained.GetRequiredService<Recorder>().Received);
            Assert.Equal(new InboxDrainResult(1, 0), await other.ProcessInboxAsync());
            Assert.Equal(["published"], other.GetRequiredService<Recorder>().Received);
        }

        /// <summary>Guards against a missing provider.</summary>
        [Fact(DisplayName = "DrainInboxAsync without a service provider throws")]
        public async Task DrainInboxAsyncWithoutProviderThrows()
        {
            _ = await Assert.ThrowsAsync<ArgumentNullException>(() => ((IServiceProvider)null!).DrainInboxAsync<DrainModule>());
        }

        private sealed class DrainModule : ModuleBase
        {
            private readonly bool failingErrorQueue;
            private readonly bool readerOnlyInbox;

            public DrainModule(bool failingErrorQueue = false, bool readerOnlyInbox = false)
                : base("drain", [typeof(InboxDrainTests).Assembly])
            {
                this.failingErrorQueue = failingErrorQueue;
                this.readerOnlyInbox = readerOnlyInbox;
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
            {
                // IntegrationEventToCommandHandlerTests also reacts to TestIntegrationEvent in every
                // module scanning this assembly; its command handler needs its own recorder.
                services.AddSingleton<Recorder>();
                services.AddSingleton<IntegrationEventToCommandHandlerTests.Recorder>();
                services.AddScoped<IMessageValidator<InboxProcessorTests.TestCommand, CommandResult>, RejectingValidator>();

                if (failingErrorQueue)
                {
                    services.RemoveAll<IErrorQueue>();
                    services.AddSingleton<IErrorQueue, FailingErrorQueue>();
                }

                if (readerOnlyInbox)
                {
                    services.RemoveAll<IInbox>();
                    services.AddSingleton<IInbox, ReaderOnlyInbox>();
                }
            }
        }

        /// <summary>Rejects the command mapped from an event whose payload is <see cref="Invalid"/>.</summary>
        private sealed class RejectingValidator : IMessageValidator<InboxProcessorTests.TestCommand, CommandResult>
        {
            public const string Invalid = "invalid";

            public ValueTask ValidateAsync(InboxProcessorTests.TestCommand request, CancellationToken cancellationToken)
                => request.Payload == Invalid
                    ? throw new MessageValidationException("Payload is invalid.")
                    : ValueTask.CompletedTask;
        }

        /// <summary>An error queue that is always down.</summary>
        private sealed class FailingErrorQueue : IErrorQueue
        {
            public const string Message = "Error queue down.";

            public ValueTask PublishFailedMessageAsync(IIntegrationEvent message, Exception exception, CancellationToken cancellationToken)
                => throw new InvalidOperationException(Message);

            public ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
                => throw new InvalidOperationException(Message);
        }

        /// <summary>An inbox written before <see cref="IInboxReceiver"/>: removes a message as it reads it.</summary>
        private sealed class ReaderOnlyInbox : IInbox
        {
            private readonly Queue<IIntegrationEvent> messages = new();

            public IReadOnlyList<IIntegrationEvent> Pending => messages.ToList();

            public async IAsyncEnumerable<IIntegrationEvent> ReadAllMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
            {
                var count = messages.Count;
                while (count-- > 0 && messages.TryDequeue(out var message))
                {
                    yield return message;
                }

                await Task.CompletedTask;
            }

            public ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
            {
                messages.Enqueue(message);
                return ValueTask.CompletedTask;
            }
        }

        private sealed class OtherModule : ModuleBase
        {
            public OtherModule()
                : base("other", [typeof(InboxDrainTests).Assembly])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
            {
                // IntegrationEventToCommandHandlerTests also reacts to TestIntegrationEvent in every
                // module scanning this assembly; its command handler needs its own recorder.
                services.AddSingleton<Recorder>();
                services.AddSingleton<IntegrationEventToCommandHandlerTests.Recorder>();
            }
        }
    }
}
