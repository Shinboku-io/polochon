using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Modules;
using Polochon.Modules;

namespace Polochon
{
    /// <summary>
    /// Describes, in <c>services.AddPolochon(p => ...)</c>, the modules this process knows and how it
    /// runs them: the only way to register a module.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A module is declared (<see cref="Declare{TModule}"/>), hosted (<see cref="Host{TModule}"/>),
    /// or both:
    /// </para>
    /// <list type="bullet">
    /// <item><description>declared and hosted: this process runs the module with its shared declaration;</description></item>
    /// <item><description>declared, not hosted: the module is a <em>facade</em> here. This process relays to
    /// its durable inbox the integration events it handles, and refuses its commands and queries,
    /// which go to the process that hosts it;</description></item>
    /// <item><description>hosted, not declared: a <em>local</em> module, unknown to other processes, with
    /// any inbox (in memory by default).</description></item>
    /// </list>
    /// <para>
    /// Every host MUST know every module, as a hosted module or a facade, so that its event bus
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
        /// Declares <typeparamref name="TModule"/> and its durable infrastructure: its inbox, and its
        /// outbox, queues and database. Every process that knows the module applies the declaration,
        /// whether it hosts the module (<see cref="Host{TModule}"/>) or not (a facade).
        /// </summary>
        /// <typeparam name="TModule">The module to declare.</typeparam>
        /// <param name="declare">Describes the module, ending with its durable inbox, e.g. <c>m => m.WithAzureQueueInbox(options)</c>.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="declare"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException"><typeparamref name="TModule"/> is already declared.</exception>
        public PolochonBuilder Declare<TModule>(Func<IModuleInboxChoice, IDurableModuleDeclaration> declare)
            where TModule : ModuleBase
        {
            ArgumentNullException.ThrowIfNull(declare);

            var registration = Registration<TModule>();
            if (registration.IsDeclared)
            {
                throw new InvalidOperationException($"{typeof(TModule).Name} is already declared: declare each module once.");
            }

            registration.IsDeclared = true;
            _ = declare(new ModuleDeclarationBuilder(registration, Services));
            return this;
        }

        /// <summary>
        /// Runs <typeparamref name="TModule"/> in this process. Declared too, it runs with its
        /// declaration; otherwise it is a local module, configured here alone.
        /// </summary>
        /// <typeparam name="TModule">The module to run.</typeparam>
        /// <param name="configure">Configures what applies only where the module runs, or <c>null</c>.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="InvalidOperationException"><typeparamref name="TModule"/> is already hosted.</exception>
        public PolochonBuilder Host<TModule>(Action<IHostedModuleBuilder>? configure = null)
            where TModule : ModuleBase
        {
            var registration = Registration<TModule>();
            if (registration.IsHosted)
            {
                throw new InvalidOperationException($"{typeof(TModule).Name} is already hosted: host each module once.");
            }

            registration.IsHosted = true;
            configure?.Invoke(new HostedModuleBuilder(registration, Services));
            return this;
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
