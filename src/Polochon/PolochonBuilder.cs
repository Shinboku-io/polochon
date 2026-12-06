using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Modules;
using Polochon.Messaging;
using Polochon.Modules;

namespace Polochon
{
    /// <summary>
    /// Describes, in <c>services.AddPolochon(p => ...)</c>, the modules this process knows and how it
    /// runs them: the only way to register a module.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A module is declared (<see cref="Declare{TModule}"/>), run here (in exactly one way: as a Host,
    /// <see cref="Host{TModule}"/>, or as a Worker, <see cref="Worker{TModule}"/>), or both declared and run:
    /// </para>
    /// <list type="bullet">
    /// <item><description>declared and run: this process runs the module with its shared declaration;</description></item>
    /// <item><description>declared, not run: the module is a <em>facade</em> here. This process relays to
    /// its inbox the integration events it handles, and to its worker inbox the worker messages it sent
    /// itself, and refuses its commands and queries, which go to the process that hosts it;</description></item>
    /// <item><description>hosted, not declared: a <em>local</em> module, unknown to other processes, with
    /// any queues (in memory by default), and no worker inbox.</description></item>
    /// </list>
    /// <para>
    /// A Host handles the module's commands and queries and processes its inbox; a Worker processes its
    /// worker inbox only. One process never runs a module both ways: workers run apart from the processes
    /// serving requests. Different modules may run in different ways in one process.
    /// </para>
    /// <para>
    /// Every host MUST know every module, as a module it runs or a facade, so that its event bus
    /// delivers each event to every module handling it. Write the declarations once, in an extension
    /// method on <see cref="PolochonBuilder"/> that every host calls.
    /// </para>
    /// </remarks>
    public sealed class PolochonBuilder
    {
        private readonly Dictionary<Type, ModuleRegistration> modules = [];

        internal PolochonBuilder(IServiceCollection services)
        {
            Services = services;
        }

        /// <summary>The host's service collection.</summary>
        public IServiceCollection Services { get; }

        /// <summary>How this process runs Polochon.</summary>
        public PolochonOptions Options { get; } = new();

        /// <summary>The modules described so far, in order.</summary>
        internal IEnumerable<ModuleRegistration> Modules => modules.Values;

        /// <summary>
        /// Turns off the event bus in this process (see <see cref="PolochonOptions.EnableEventBus"/>):
        /// it does not relay outboxes, and another process must relay those of the modules hosted here.
        /// </summary>
        /// <returns>The same builder, for chaining.</returns>
        public PolochonBuilder WithoutEventBus()
        {
            Options.EnableEventBus = false;
            return this;
        }

        /// <summary>
        /// Declares <typeparamref name="TModule"/> and its infrastructure: its queue pairs (outbox, inbox,
        /// worker inbox) and database. Every process that knows the module applies the declaration, whether
        /// it runs the module (<see cref="Host{TModule}"/>, <see cref="Worker{TModule}"/>) or not (a facade).
        /// A queue pair the declaration does not choose is the in-memory one.
        /// </summary>
        /// <typeparam name="TModule">The module to declare.</typeparam>
        /// <param name="declare">Describes the module, e.g. <c>m => m.WithAzureQueueInbox(options).WithSqlServerOutbox&lt;TContext&gt;()</c>, or <c>null</c> for in-memory queues.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="InvalidOperationException"><typeparamref name="TModule"/> is already declared.</exception>
        public PolochonBuilder Declare<TModule>(Func<IModuleDeclaration, IModuleDeclaration>? declare = null)
            where TModule : ModuleBase
        {
            var registration = Registration<TModule>();
            if (registration.IsDeclared)
            {
                throw new InvalidOperationException($"{typeof(TModule).Name} is already declared: declare each module once.");
            }

            registration.IsDeclared = true;
            _ = declare?.Invoke(new ModuleDeclarationBuilder(registration, Services));
            return this;
        }

        /// <summary>
        /// Runs <typeparamref name="TModule"/> as a Host in this process: it handles the module's commands
        /// and queries, and processes its inbox with a message pump until the process stops (turn it off with
        /// <c>h.WithoutInboxProcessing()</c>). Declared too, it runs with its declaration; otherwise it is a
        /// local module, configured here alone.
        /// </summary>
        /// <typeparam name="TModule">The module to run.</typeparam>
        /// <param name="configure">Configures what applies only where the module runs, or <c>null</c>.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="InvalidOperationException"><typeparamref name="TModule"/> already runs here, as a Host or a Worker.</exception>
        public PolochonBuilder Host<TModule>(Action<IHostedModuleBuilder>? configure = null)
            where TModule : ModuleBase
        {
            var registration = Run<TModule>(ModuleMode.Host);
            registration.Processing = new InboxProcessingOptions();
            configure?.Invoke(new HostedModuleBuilder(registration, Services));
            return this;
        }

        /// <summary>
        /// Runs <typeparamref name="TModule"/> as a Worker in this process: it processes the module's worker
        /// inbox only - once per request by default (<c>host.RunWorkerAsync()</c>), or until the process stops
        /// with <c>w.WithContinuousProcessing()</c> - with the module's worker-only services and worker message
        /// handlers. The module must be declared with a worker inbox (<c>m.WithWorker(...)</c>).
        /// </summary>
        /// <typeparam name="TModule">The module to run.</typeparam>
        /// <param name="configure">Configures what applies only where the module runs as a Worker, or <c>null</c>.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="InvalidOperationException"><typeparamref name="TModule"/> already runs here, as a Host or a Worker.</exception>
        public PolochonBuilder Worker<TModule>(Action<IWorkerModuleBuilder>? configure = null)
            where TModule : ModuleBase
        {
            var registration = Run<TModule>(ModuleMode.Worker);
            configure?.Invoke(new WorkerModuleBuilder(registration, Services));
            return this;
        }

        private ModuleRegistration Run<TModule>(ModuleMode mode)
            where TModule : ModuleBase
        {
            var registration = Registration<TModule>();
            var name = typeof(TModule).Name;
            switch (registration.Mode)
            {
                case null:
                    registration.Mode = mode;
                    return registration;
                case var current when current == mode:
                    throw new InvalidOperationException(mode == ModuleMode.Host
                        ? $"{name} is already hosted: host each module once."
                        : $"{name} already runs as a Worker: register each Worker once.");
                default:
                    throw new InvalidOperationException(
                        $"{name} cannot run both as a Host and as a Worker in one process: workers run apart from the processes serving requests. Register Host<{name}> and Worker<{name}> in different processes.");
            }
        }

        private ModuleRegistration Registration<TModule>()
            where TModule : ModuleBase
        {
            if (!modules.TryGetValue(typeof(TModule), out var registration))
            {
                registration = new ModuleRegistration(typeof(TModule), static sp => ActivatorUtilities.CreateInstance<TModule>(sp));
                modules.Add(typeof(TModule), registration);
            }

            return registration;
        }
    }
}
