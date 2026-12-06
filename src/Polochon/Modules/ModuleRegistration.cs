using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Modules;
using Polochon.Messaging;

namespace Polochon.Modules
{
    /// <summary>
    /// What <c>AddPolochon(p => ...)</c> was told about one module: whether it is declared, how this
    /// process runs it (Host, Worker, or not at all), and the callbacks configuring its container.
    /// </summary>
    internal sealed class ModuleRegistration
    {
        public ModuleRegistration(Type moduleType, Func<IServiceProvider, ModuleBase> create)
        {
            ModuleType = moduleType;
            Create = create;
        }

        public Type ModuleType { get; }

        /// <summary>Creates the module from the host's root provider.</summary>
        public Func<IServiceProvider, ModuleBase> Create { get; }

        /// <summary>Whether the module is declared (<c>p.Declare</c>).</summary>
        public bool IsDeclared { get; set; }

        /// <summary>Whether the module's declaration has a worker inbox (<c>m.WithWorker</c>).</summary>
        public bool HasWorker { get; set; }

        /// <summary>How this process runs the module: <c>null</c> when it does not (a facade).</summary>
        public ModuleMode? Mode { get; set; }

        /// <summary>
        /// For a Host, its inbox pump's options, or <c>null</c> when the pump is off; for a Worker, its
        /// continuous processing's options, or <c>null</c> when it drains on request.
        /// </summary>
        public InboxProcessingOptions? Processing { get; set; }

        /// <summary>Whether <see cref="Processing"/> was set explicitly, so it is set once.</summary>
        public bool ProcessingConfigured { get; set; }

        /// <summary>Declared but not run here: this process only relays messages to its queues.</summary>
        public bool IsFacade => IsDeclared && Mode is null;

        /// <summary>Run here but not declared: no other process knows the module.</summary>
        public bool IsLocal => Mode is not null && !IsDeclared;

        /// <summary>The declaration's callbacks: they run in every process that knows the module.</summary>
        public List<Action<IServiceCollection, IModularModule, IServiceProvider>> DeclarationCallbacks { get; } = [];

        /// <summary>The Host's or Worker's callbacks: they run only where the module runs, after the declaration's.</summary>
        public List<Action<IServiceCollection, IModularModule, IServiceProvider>> RunCallbacks { get; } = [];
    }

    /// <summary>How a process runs a module it knows.</summary>
    internal enum ModuleMode
    {
        /// <summary>Commands, queries and the inbox (<c>p.Host</c>).</summary>
        Host,

        /// <summary>The worker inbox only (<c>p.Worker</c>).</summary>
        Worker,
    }
}
