using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Abstractions.Results;
using Polochon.Abstractions.Telemetry;
using Polochon.Messaging;
using Polochon.Modules;
using Polochon.Tests.Telemetry;
using Polochon.Tests.Workers;
using Xunit;

namespace Polochon.Tests.Messaging
{
    /// <summary>
    /// Tests that a Worker runs each worker message through the module's message pipeline, as a command - the
    /// kernel's behaviors, the application's pipeline behaviors and validators, then the one handler - and
    /// settles it from the outcome: complete, poison, or retry.
    /// </summary>
    public sealed class WorkerMessagePipelineTests
    {
        /// <summary>The application's pipeline behavior and validator run for a worker message, before its handler.</summary>
        [Fact(DisplayName = "A worker message goes through the module's pipeline behaviors and validators, then its handler")]
        public async Task WorkerMessageGoesThroughThePipeline()
        {
            await using var provider = await StartAsync(p => Declare(p).Worker<PipelineWorkerModule>());
            var module = Module(provider);
            await SeedAsync(module, new DoWork("a"));

            var result = Assert.Single(await provider.DrainWorkersAsync()).Value;

            Assert.Equal(new InboxDrainResult(1, 0), result);
            Assert.Equal(["behavior DoWork", "validator a", "result OK"], module.GetRequiredService<PipelineTrace>().Entries);
            Assert.Equal(["a"], module.GetRequiredService<WorkLog>().Done);
            Assert.Equal(0, await WorkerInboxMonitor(module).CountAsync(CancellationToken.None));
        }

        /// <summary>
        /// A validator rejecting a worker message moves it to the worker poison queue, whatever code it gives, and
        /// the handler never runs.
        /// </summary>
        [Fact(DisplayName = "A worker message a validator rejects goes to the worker poison queue")]
        public async Task ValidatorRejectionPoisons()
        {
            await using var provider = await StartAsync(p => Declare(p).Worker<PipelineWorkerModule>());
            var module = Module(provider);
            await SeedAsync(module, new DoWork("invalid"));

            var result = Assert.Single(await provider.DrainWorkersAsync()).Value;

            Assert.Equal(1, result.DeadLettered);
            Assert.Null(result.Error);
            Assert.Empty(module.GetRequiredService<WorkLog>().Done);
            var poisoned = Assert.Single((await WorkerPoisonQueue(module).PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.Contains(nameof(MessageValidationException), poisoned.LastError, StringComparison.Ordinal);
            Assert.Contains("This work is not allowed.", poisoned.LastError, StringComparison.Ordinal);
            Assert.Equal(0, await WorkerInboxMonitor(module).CountAsync(CancellationToken.None));
        }

        /// <summary>A handler reporting a validation failure, or throwing a poison exception, poisons the message.</summary>
        /// <param name="payload">What the handler does: report a validation failure, or throw a <see cref="PoisonMessageException"/>.</param>
        /// <param name="error">What the poison queue records.</param>
        [Theory(DisplayName = "A worker message the handler finds invalid goes to the worker poison queue")]
        [InlineData("invalid-result", nameof(WorkerMessageHandlingException))]
        [InlineData("poison", nameof(PoisonMessageException))]
        public async Task HandlerInvalidationPoisons(string payload, string error)
        {
            await using var provider = await StartAsync(p => Declare(p).Worker<PipelineWorkerModule>());
            var module = Module(provider);
            await SeedAsync(module, new DoWork(payload));

            var result = Assert.Single(await provider.DrainWorkersAsync()).Value;

            Assert.Equal(new InboxDrainResult(1, 1) { DeadLettered = 1 }, result);
            var poisoned = Assert.Single((await WorkerPoisonQueue(module).PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.Contains(error, poisoned.LastError, StringComparison.Ordinal);
            Assert.Equal(0, await WorkerInboxMonitor(module).CountAsync(CancellationToken.None));
        }

        /// <summary>
        /// A handler reporting a failure that is not a validation failure, or throwing (reported as an unexpected
        /// error, and logged, as for a command), leaves the message in the worker inbox, retried later.
        /// </summary>
        /// <param name="payload">What the handler does: report a failure, or throw.</param>
        /// <param name="status">The status of the failed result.</param>
        [Theory(DisplayName = "A worker message whose handling fails otherwise is retried")]
        [InlineData("busy", "BUSY")]
        [InlineData("boom", "UNEXPECTED_ERROR")]
        public async Task OtherFailureIsRetried(string payload, string status)
        {
            await using var provider = await StartAsync(p => Declare(p).Worker<PipelineWorkerModule>(w => w.ConfigureModule((s, _, _) => s.AddLogging(l => l.AddFakeLogging()))));
            var module = Module(provider);
            await SeedAsync(module, new DoWork(payload));

            var result = Assert.Single(await provider.DrainWorkersAsync()).Value;

            Assert.Equal(0, result.DeadLettered);
            var failure = Assert.IsType<WorkerMessageHandlingException>(result.Error);
            Assert.False(failure.IsPoison);
            Assert.Equal(status, failure.Result.Result.Status);

            // The application's behavior sees the handler's result, or the exception the kernel's behavior then reports.
            Assert.Equal(
                payload == "boom" ? ["behavior DoWork", "validator boom"] : ["behavior DoWork", $"validator {payload}", $"result {status}"],
                module.GetRequiredService<PipelineTrace>().Entries);
            var waiting = Assert.Single((await WorkerInboxMonitor(module).PeekAsync(null, 10, CancellationToken.None)).Messages);
            Assert.NotNull(waiting.VisibleAt);
            Assert.Equal(0, await WorkerPoisonQueue(module).CountAsync(CancellationToken.None));

            var unexpected = module.ServiceProvider.GetFakeLogCollector().GetSnapshot()
                .Where(record => record.Level == LogLevel.Error && record.Message == "Unexpected error while handling DoWork.");
            Assert.Equal(payload == "boom" ? 1 : 0, unexpected.Count());
        }

        /// <summary>A worker message is traced like a command, as the kind <c>worker_message</c>, with its result.</summary>
        [Fact(DisplayName = "A worker message is traced as a worker_message, with its result")]
        public async Task WorkerMessageIsTraced()
        {
            using var activities = new ActivityCollector(PolochonTelemetry.GetModuleSourceName(PipelineWorkerModule.ModuleName2));
            await using var provider = await StartAsync(p => Declare(p).Worker<PipelineWorkerModule>());
            var module = Module(provider);
            await SeedAsync(module, new DoWork("traced"), new DoWork("busy"));

            _ = await provider.DrainWorkersAsync();

            var traced = activities.Activities.Where(x => x.DisplayName == nameof(DoWork)).ToList();
            Assert.Equal(2, traced.Count);
            Assert.All(traced, activity => Assert.Equal("worker_message", activity.GetTagItem(PolochonTelemetry.MessageKindTag)));
            Assert.All(traced, activity => Assert.Equal(PipelineWorkerModule.ModuleName2, activity.GetTagItem(PolochonTelemetry.ModuleTag)));
            Assert.Equal(["OK", "BUSY"], traced.Select(x => x.GetTagItem(PolochonTelemetry.ResultCodeTag)));
        }

        /// <summary>
        /// Only a Worker registers a worker message's validators, like its handler, so they may depend on worker-only
        /// services; and a worker message is no command, so no dispatcher sends it.
        /// </summary>
        [Fact(DisplayName = "Worker message validators are registered only in Worker mode")]
        public async Task ValidatorsOnlyInWorkerMode()
        {
            await using var hostProvider = await StartAsync(p => Declare(p).Host<PipelineWorkerModule>(h => h.WithoutInboxProcessing()), validate: true);
            await using var workerProvider = await StartAsync(p => Declare(p).Worker<PipelineWorkerModule>(), validate: true);

            using var hostScope = Module(hostProvider).ServiceProvider.CreateScope();
            using var workerScope = Module(workerProvider).ServiceProvider.CreateScope();
            Assert.Empty(hostScope.ServiceProvider.GetServices<IMessageValidator<DoWork, CommandResult>>());
            _ = Assert.IsType<DoWorkValidator>(Assert.Single(workerScope.ServiceProvider.GetServices<IMessageValidator<DoWork, CommandResult>>()));
            Assert.False(typeof(ICommand<CommandResult>).IsAssignableFrom(typeof(DoWork)));
        }

        /// <summary>Like a command, a worker message type has one handler: a module with several fails when it starts, in every mode.</summary>
        [Fact(DisplayName = "Several handlers for one worker message type throw")]
        public void SeveralHandlersThrow()
        {
            var types = EmitHandlers(nameof(SeveralHandlersThrow), "FirstDoWorkHandler", "SecondDoWorkHandler");

            var exception = Assert.Throws<InvalidOperationException>(() => WorkerMessageHandlers.ThrowIfSeveralHandlers("several", [typeof(DoWorkHandler), .. types]));

            Assert.Contains("Module 'several' has several handlers for the worker message DoWork", exception.Message, StringComparison.Ordinal);
            Assert.Contains("FirstDoWorkHandler", exception.Message, StringComparison.Ordinal);
            Assert.Contains("SecondDoWorkHandler", exception.Message, StringComparison.Ordinal);
            Assert.Contains(typeof(DoWorkHandler).FullName!, exception.Message, StringComparison.Ordinal);
            WorkerMessageHandlers.ThrowIfSeveralHandlers("one", [typeof(DoWorkHandler), typeof(WorkLog)]);
        }

        /// <summary>A module whose assemblies have several handlers for one worker message type fails at startup.</summary>
        [Fact(DisplayName = "A module with several handlers for one worker message type fails at startup")]
        public async Task ModuleWithSeveralHandlersFailsAtStartup()
        {
            var assembly = EmitHandlers(nameof(ModuleWithSeveralHandlersFailsAtStartup), "FirstDoWorkHandler", "SecondDoWorkHandler")[0].Assembly;
            var module = new EmittedModule(assembly);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => module.InitializeAsync());

            Assert.Contains("Module 'emitted' has several handlers for the worker message DoWork", exception.Message, StringComparison.Ordinal);
        }

        private static Type[] EmitHandlers(string assemblyName, params string[] names)
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(assemblyName), AssemblyBuilderAccess.Run);
            var module = assembly.DefineDynamicModule(assemblyName);
            var types = new List<Type>();
            foreach (var name in names)
            {
                var type = module.DefineType(name, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
                type.AddInterfaceImplementation(typeof(IWorkerMessageHandler<DoWork>));
                _ = type.DefineDefaultConstructor(MethodAttributes.Public);
                var method = type.DefineMethod(
                    "HandleAsync",
                    MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                    typeof(ValueTask<CommandResult>),
                    [typeof(DoWork), typeof(CancellationToken)]);
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Newobj, typeof(NotSupportedException).GetConstructor(Type.EmptyTypes)!);
                il.Emit(OpCodes.Throw);
                types.Add(type.CreateType());
            }

            return [.. types];
        }

        private static PolochonBuilder Declare(PolochonBuilder p)
            => p.Declare<PipelineWorkerModule>(m => m.WithTestDurableInbox().WithWorker(w => w.WithTestDurableInbox()));

        private static PipelineWorkerModule Module(IServiceProvider provider)
            => provider.GetServices<IModularModule>().OfType<PipelineWorkerModule>().Single();

        private static IInboxMonitor WorkerInboxMonitor(ModuleBase module)
            => module.ServiceProvider.GetRequiredKeyedService<IInboxMonitor>(PolochonQueueKeys.Worker);

        private static IPoisonQueueMonitor WorkerPoisonQueue(ModuleBase module)
            => module.ServiceProvider.GetRequiredKeyedService<IPoisonQueueMonitor>(PolochonQueueKeys.Worker);

        private static async Task SeedAsync(ModuleBase module, params IQueuedMessage[] messages)
        {
            var inbox = module.ServiceProvider.GetRequiredKeyedService<IInbox>(PolochonQueueKeys.Worker);
            foreach (var message in messages)
            {
                await inbox.PublishMessageAsync(message, CancellationToken.None);
            }
        }

        private static async Task<ServiceProvider> StartAsync(Action<PolochonBuilder> configure, bool validate = false)
        {
            var services = new ServiceCollection().AddLogging();
            _ = services.AddPolochon(configure);
            var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = validate, ValidateScopes = validate });

            // Only the lifecycle service: the event bus and the pumps must not run concurrently with the test.
            await provider.GetServices<IHostedService>().OfType<LifecycleService>().Single().StartAsync(CancellationToken.None);
            return provider;
        }

        /// <summary>The worker module under a name of its own, so its telemetry is told apart from other tests'.</summary>
        private sealed class PipelineWorkerModule : WorkerModule
        {
            public const string ModuleName2 = "pipeline-worker-module";

            public PipelineWorkerModule()
                : base(ModuleName2)
            {
            }
        }

        /// <summary>A module scanning an emitted assembly, with two handlers for <see cref="DoWork"/>.</summary>
        private sealed class EmittedModule(Assembly assembly) : ModuleBase("emitted", [assembly]);
    }
}
