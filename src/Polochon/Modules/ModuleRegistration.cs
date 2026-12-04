using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Modules;

namespace Polochon.Modules
{
    /// <summary>
    /// What <c>AddPolochon(p => ...)</c> was told about one module: whether it is declared, hosted,
    /// or both, and the callbacks configuring its container.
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

        /// <summary>Whether this process runs the module (<c>p.Host</c>).</summary>
        public bool IsHosted { get; set; }

        /// <summary>Declared but not hosted: this process only relays events to its inbox.</summary>
        public bool IsFacade => IsDeclared && !IsHosted;

        /// <summary>Hosted but not declared: no other process knows the module.</summary>
        public bool IsLocal => IsHosted && !IsDeclared;

        /// <summary>The declaration's callbacks: they run in every process that knows the module.</summary>
        public List<Action<IServiceCollection, IModularModule, IServiceProvider>> DeclarationCallbacks { get; } = [];

        /// <summary>The host's callbacks: they run only where the module runs, after the declaration's.</summary>
        public List<Action<IServiceCollection, IModularModule, IServiceProvider>> HostCallbacks { get; } = [];
    }
}
