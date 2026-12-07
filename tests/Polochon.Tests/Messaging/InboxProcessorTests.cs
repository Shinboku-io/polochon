using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Abstractions.Results;
using Polochon.Messaging;
using Polochon.Modules;
using Polochon.Tests.Domain;
using Xunit;

namespace Polochon.Tests.Messaging
{
    /// <summary>
    /// Tests for <see cref="InboxProcessor"/>, a Host's message pump, and its registration: a message
    /// published into a module's own inbox is picked up and dispatched through that module's
    /// notification pipeline - end to end, the same path an
    /// <see cref="IntegrationEventToCommandHandler{TEvent, TCommand}"/> is built for.
    /// </summary>
    public sealed class InboxProcessorTests
    {
        /// <summary>The command <see cref="TestEventToCommandHandler"/> maps <see cref="TestIntegrationEvent"/> to.</summary>
        public sealed record TestCommand : ICommand
        {
            /// <summary>Creates the command with the given payload.</summary>
            public TestCommand(string payload)
            {
                Payload = payload;
            }

            /// <summary>An arbitrary marker value, carried over from the source event.</summary>
            public string Payload { get; init; }
        }

        /// <summary>Shared, DI-resolved sink that the command handler appends to, so tests can assert on it.</summary>
        public sealed class Recorder
        {
            /// <summary>The payloads received so far, in handling order.</summary>
            public List<string> Received { get; } = [];
        }

        /// <summary>Handles the mapped command by recording it - stands in for real business logic.</summary>
        public sealed class TestCommandHandler : ICommandHandler<TestCommand>
        {
            private readonly Recorder recorder;

            /// <summary>Creates the handler with the shared recorder to append to.</summary>
            public TestCommandHandler(Recorder recorder)
            {
                this.recorder = recorder;
            }

            /// <inheritdoc/>
            public ValueTask<CommandResult> HandleAsync(TestCommand command, CancellationToken cancellationToken = default)
            {
                if (command.Payload == "boom")
                {
                    throw new InvalidOperationException("Simulated handler failure.");
                }

                recorder.Received.Add(command.Payload);
                return ValueTask.FromResult(CommandResult.Success());
            }
        }

        /// <summary>Translates <see cref="TestIntegrationEvent"/> into <see cref="TestCommand"/>.</summary>
        public sealed class TestEventToCommandHandler : IntegrationEventToCommandHandler<TestIntegrationEvent, TestCommand>
        {
            /// <summary>Creates the handler, forwarding the dispatcher to the base class.</summary>
            public TestEventToCommandHandler(IPolochonDispatcher dispatcher)
                : base(dispatcher)
            {
            }

            /// <inheritdoc/>
            protected override TestCommand Map(TestIntegrationEvent integrationEvent)
                => new(integrationEvent.Payload);
        }

        /// <summary>Minimal module used to exercise a real, initialized module's inbox and its processor.</summary>
        private sealed class FakeModule : ModuleBase
        {
            public FakeModule()
                : base("fake-inbox", [typeof(InboxProcessorTests).Assembly])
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

        /// <summary>The default clock is documented as one second.</summary>
        [Fact(DisplayName = "The default clock is one second")]
        public void DefaultClockIsOneSecond()
        {
            Assert.Equal(TimeSpan.FromSeconds(1), InboxProcessor.DefaultClock);
        }

        /// <summary>
        /// A message published into the module's own inbox - as the cross-module EventBus would -
        /// is drained on the next clock tick and dispatched through the module's notification
        /// pipeline, ending up at the mapped command's own handler.
        /// </summary>
        [Fact(DisplayName = "The pump dispatches a message of its inbox to the mapped command's handler")]
        public async Task PumpDispatchesMappedCommand()
        {
            await using var module = new FakeModule();
            await module.InitializeAsync();

            var inboxWriter = module.GetRequiredService<IInboxWriter>();
            await inboxWriter.PublishMessageAsync(new TestIntegrationEvent("via-inbox"), CancellationToken.None);

            var processor = new InboxProcessor(module, TimeSpan.FromMilliseconds(20), NullLogger<InboxProcessor>.Instance);
            await processor.StartAsync(CancellationToken.None);
            try
            {
                var recorder = module.GetRequiredService<Recorder>();
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (recorder.Received.Count == 0 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(10);
                }

                Assert.Equal(["via-inbox"], recorder.Received);
            }
            finally
            {
                await processor.StopAsync(CancellationToken.None);
            }
        }

        /// <summary>
        /// When the mapped command's handler throws, the event is valid, so the failure is the
        /// process's: the message stays in the inbox, hidden until its retry delay passes, and is
        /// never routed to the module's <see cref="IPoisonQueue"/>.
        /// </summary>
        [Fact(DisplayName = "A failing valid message stays in the inbox for a later retry and is never sent to the error queue")]
        public async Task FailingValidMessageIsRetriedNotDeadLettered()
        {
            await using var module = new FakeModule();
            await module.InitializeAsync();

            var inboxWriter = module.GetRequiredService<IInboxWriter>();
            await inboxWriter.PublishMessageAsync(new TestIntegrationEvent("boom"), CancellationToken.None);

            var options = new InboxProcessingOptions { Clock = TimeSpan.FromMilliseconds(10), RetryDelay = TimeSpan.FromMilliseconds(10) };
            var processor = new InboxProcessor(module, options, NullLogger<InboxProcessor>.Instance);
            await processor.StartAsync(CancellationToken.None);
            await Task.Delay(300);
            await processor.StopAsync(CancellationToken.None);

            Assert.Empty(((MemoryPoisonQueue)module.GetRequiredService<IPoisonQueue>()).Failures);

            // Still in the inbox, hidden until its retry delay passes, with the reason.
            var waiting = Assert.Single((await module.GetRequiredService<IInboxMonitor>().PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.NotNull(waiting.VisibleAt);
            Assert.Contains(nameof(IntegrationEventHandlingException), waiting.LastError, StringComparison.Ordinal);
        }

        /// <summary>A module run as a Host gets a message pump on its inbox, by default.</summary>
        [Fact(DisplayName = "A Host gets a message pump on its inbox by default")]
        public void HostGetsAMessagePumpByDefault()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            _ = services.AddPolochon(p => p.Host<FakeModule>());

            using var provider = services.BuildServiceProvider();

            _ = Assert.Single(provider.GetServices<IHostedService>().OfType<InboxProcessor>());
        }

        /// <summary><c>WithoutInboxProcessing</c> turns a Host's message pump off, and returns the same builder.</summary>
        [Fact(DisplayName = "WithoutInboxProcessing turns the message pump off and returns the same builder")]
        public void WithoutInboxProcessingTurnsThePumpOff()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            IHostedModuleBuilder? builder = null;
            IHostedModuleBuilder? result = null;

            _ = services.AddPolochon(p => p.Host<FakeModule>(h =>
            {
                builder = h;
                result = h.WithoutInboxProcessing();
            }));

            Assert.NotNull(builder);
            Assert.Same(builder, result);
            using var provider = services.BuildServiceProvider();
            Assert.Empty(provider.GetServices<IHostedService>().OfType<InboxProcessor>());
        }

        /// <summary><c>WithInboxProcessing</c> tunes the message pump, which stays on, and returns the same builder.</summary>
        [Fact(DisplayName = "WithInboxProcessing tunes the message pump and returns the same builder")]
        public void WithInboxProcessingKeepsThePump()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            IHostedModuleBuilder? builder = null;
            IHostedModuleBuilder? result = null;

            _ = services.AddPolochon(p => p.Host<FakeModule>(h =>
            {
                builder = h;
                result = h.WithInboxProcessing(new InboxProcessingOptions { Clock = TimeSpan.FromSeconds(5) });
            }));

            Assert.NotNull(builder);
            Assert.Same(builder, result);
            using var provider = services.BuildServiceProvider();
            _ = Assert.Single(provider.GetServices<IHostedService>().OfType<InboxProcessor>());
        }

        /// <summary>A Host's inbox processing is configured once.</summary>
        [Fact(DisplayName = "Configuring a Host's inbox processing twice throws")]
        public void InboxProcessingConfiguredTwiceThrows()
        {
            var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p => p
                .Host<FakeModule>(h => h.WithoutInboxProcessing().WithInboxProcessing(new InboxProcessingOptions()))));

            Assert.Contains("already configured", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A durable inbox is read when the pump starts, on its clock, and on every delivery.</summary>
        [Fact(DisplayName = "The pump of a durable inbox reads it on startup and on its clock")]
        public async Task DurableInboxIsPolledOnItsClock()
        {
            await using var module = new CountingModule();
            await module.InitializeAsync();
            var inbox = (CountingInbox)module.GetRequiredService<IInbox>();

            var processor = new InboxProcessor(module, new InboxProcessingOptions { Clock = TimeSpan.FromMilliseconds(20) }, NullLogger<InboxProcessor>.Instance);
            await processor.StartAsync(CancellationToken.None);
            try
            {
                await WaitUntilAsync(() => inbox.ReadCount >= 3);

                Assert.True(inbox.ReadCount >= 3);
            }
            finally
            {
                await processor.StopAsync(CancellationToken.None);
            }
        }

        /// <summary>A delivery of this process wakes the pump of a durable inbox before its clock.</summary>
        [Fact(DisplayName = "A delivery wakes the pump of a durable inbox before its clock")]
        public async Task DeliveryWakesTheDurableInboxPump()
        {
            await using var module = new CountingModule();
            await module.InitializeAsync();
            var inbox = (CountingInbox)module.GetRequiredService<IInbox>();
            var recorder = module.GetRequiredService<Recorder>();

            var processor = new InboxProcessor(module, new InboxProcessingOptions { Clock = TimeSpan.FromMinutes(10) }, NullLogger<InboxProcessor>.Instance);
            await processor.StartAsync(CancellationToken.None);
            try
            {
                await WaitUntilAsync(() => inbox.ReadCount >= 1);
                await Task.Delay(100);
                Assert.Equal(1, inbox.ReadCount);

                await module.Inbox.PublishMessageAsync(new TestIntegrationEvent("delivered"), CancellationToken.None);
                await WaitUntilAsync(() => recorder.Received.Count == 1);

                Assert.Equal(["delivered"], recorder.Received);
                Assert.Equal(2, inbox.ReadCount);
            }
            finally
            {
                await processor.StopAsync(CancellationToken.None);
            }
        }

        /// <summary>The pump processes messages already in the inbox when it starts.</summary>
        [Fact(DisplayName = "The pump processes messages already in the inbox when it starts")]
        public async Task PumpProcessesMessagesLeftInInboxAtStartup()
        {
            await using var module = new FakeModule();
            await module.InitializeAsync();

            // Written straight to the inbox, as a previous run would have left it: no signal raised.
            await module.GetRequiredService<IInboxWriter>().PublishMessageAsync(new TestIntegrationEvent("left-over"), CancellationToken.None);

            var processor = new InboxProcessor(module, new InboxProcessingOptions(), NullLogger<InboxProcessor>.Instance);
            await processor.StartAsync(CancellationToken.None);
            try
            {
                var recorder = module.GetRequiredService<Recorder>();
                await WaitUntilAsync(() => recorder.Received.Count == 1);

                Assert.Equal(["left-over"], recorder.Received);
            }
            finally
            {
                await processor.StopAsync(CancellationToken.None);
            }
        }

        /// <summary>
        /// An in-memory inbox is not polled: a message written without a delivery's signal waits for the next
        /// delivery (or the idle sweep), whatever the clock.
        /// </summary>
        [Fact(DisplayName = "The pump of an in-memory inbox does not poll it")]
        public async Task MemoryInboxIsNotPolled()
        {
            await using var module = new FakeModule();
            await module.InitializeAsync();
            var recorder = module.GetRequiredService<Recorder>();

            var processor = new InboxProcessor(module, new InboxProcessingOptions { Clock = TimeSpan.FromMilliseconds(10) }, NullLogger<InboxProcessor>.Instance);
            await processor.StartAsync(CancellationToken.None);
            try
            {
                // Let the startup read pass, then write without signaling.
                await Task.Delay(100);
                await module.GetRequiredService<IInboxWriter>().PublishMessageAsync(new TestIntegrationEvent("unsignaled"), CancellationToken.None);
                await Task.Delay(300);
                Assert.Empty(recorder.Received);

                await module.Inbox.PublishMessageAsync(new TestIntegrationEvent("signaled"), CancellationToken.None);
                await WaitUntilAsync(() => recorder.Received.Count == 2);

                Assert.Equal(["unsignaled", "signaled"], recorder.Received);
            }
            finally
            {
                await processor.StopAsync(CancellationToken.None);
            }
        }

        /// <summary>The idle sweep reads an in-memory inbox once idle, for messages no delivery signaled.</summary>
        [Fact(DisplayName = "The idle sweep reads an in-memory inbox once idle")]
        public async Task IdleSweepReadsUnsignaledMessage()
        {
            await using var module = new FakeModule();
            await module.InitializeAsync();
            var recorder = module.GetRequiredService<Recorder>();

            var options = new InboxProcessingOptions { IdleSweep = TimeSpan.FromMilliseconds(50) };
            var processor = new InboxProcessor(module, options, NullLogger<InboxProcessor>.Instance);
            await processor.StartAsync(CancellationToken.None);
            try
            {
                await Task.Delay(100);
                await module.GetRequiredService<IInboxWriter>().PublishMessageAsync(new TestIntegrationEvent("swept"), CancellationToken.None);
                await WaitUntilAsync(() => recorder.Received.Count == 1);

                Assert.Equal(["swept"], recorder.Received);
            }
            finally
            {
                await processor.StopAsync(CancellationToken.None);
            }
        }

        /// <summary>The processing options' defaults.</summary>
        [Fact(DisplayName = "Inbox processing options have documented defaults")]
        public void InboxProcessingOptionsDefaults()
        {
            var options = new InboxProcessingOptions();

            Assert.Equal(InboxProcessor.DefaultClock, options.Clock);
            Assert.Equal(TimeSpan.FromMinutes(1), options.IdleSweep);
            Assert.Equal(TimeSpan.FromSeconds(5), options.RetryDelay);
            Assert.Equal(InboxProcessingOptions.DefaultMaxConsecutiveFailures, options.MaxConsecutiveFailures);
        }

        /// <summary>Invalid inbox processing options are rejected.</summary>
        [Fact(DisplayName = "Invalid inbox processing options are rejected")]
        public async Task InvalidInboxProcessingOptionsAreRejected()
        {
            await using var module = new FakeModule();

            InboxProcessingOptions[] invalid =
            [
                new() { Clock = TimeSpan.Zero },
                new() { IdleSweep = TimeSpan.FromSeconds(-1) },
                new() { RetryDelay = TimeSpan.Zero },
                new() { MaxConsecutiveFailures = 0 },
            ];

            foreach (var options in invalid)
            {
                _ = Assert.Throws<ArgumentOutOfRangeException>(() => new InboxProcessor(module, options, NullLogger<InboxProcessor>.Instance));
                _ = Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddPolochon(p => p.Host<FakeModule>(h => h.WithInboxProcessing(options))));
            }

            _ = Assert.Throws<ArgumentNullException>(() => new InboxProcessor(module, (InboxProcessingOptions)null!, NullLogger<InboxProcessor>.Instance));
            _ = Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddPolochon(p => p.Host<FakeModule>(h => h.WithInboxProcessing(null!))));
        }

        /// <summary>The inbox signal coalesces deliveries raised before a wait.</summary>
        [Fact(DisplayName = "The inbox signal coalesces deliveries raised before a wait")]
        public async Task InboxSignalCoalescesDeliveries()
        {
            var signal = new InboxSignal();
            signal.Notify();
            signal.Notify();

            await signal.WaitAsync(CancellationToken.None);

            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await signal.WaitAsync(timeout.Token));
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!condition() && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }
        }

        /// <summary>An inbox counting how often it is read, taken for a durable one (it is no MemoryInbox).</summary>
        private sealed class CountingInbox : IInbox
        {
            private readonly MemoryInbox inner;
            private int readCount;

            public CountingInbox(IPoisonQueue errorQueue, MemoryMessagingOptions options)
            {
                inner = new MemoryInbox(errorQueue, options);
            }

            public int ReadCount => Volatile.Read(ref readCount);

            public IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync(CancellationToken cancellationToken)
            {
                _ = Interlocked.Increment(ref readCount);
                return inner.ReceiveMessagesAsync(cancellationToken);
            }

            public IAsyncEnumerable<IQueuedMessage> ReadAllMessagesAsync(CancellationToken cancellationToken)
                => inner.ReadAllMessagesAsync(cancellationToken);

            public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken)
                => inner.PublishMessageAsync(message, cancellationToken);

            public MessageValidation Validate(IQueuedMessage message) => inner.Validate(message);
        }

        /// <summary><see cref="FakeModule"/> with a <see cref="CountingInbox"/> in place of its default inbox.</summary>
        private sealed class CountingModule : ModuleBase
        {
            public CountingModule()
                : base("counting-inbox", [typeof(InboxProcessorTests).Assembly])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
            {
                // IntegrationEventToCommandHandlerTests also reacts to TestIntegrationEvent in every
                // module scanning this assembly; its command handler needs its own recorder.
                services.AddSingleton<Recorder>();
                services.AddSingleton<IntegrationEventToCommandHandlerTests.Recorder>();
                services.AddSingleton<IInbox, CountingInbox>();
            }
        }
    }
}
