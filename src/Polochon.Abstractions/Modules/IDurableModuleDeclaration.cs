using Microsoft.Extensions.DependencyInjection;

namespace Polochon.Abstractions.Modules
{
    /// <summary>
    /// A module's declaration once its durable inbox is chosen (see <see cref="IModuleInboxChoice"/>):
    /// what <c>p.Declare&lt;TModule&gt;(m => ...)</c> returns. Every process that knows the module
    /// applies it, whether it runs the module (<c>p.Host&lt;TModule&gt;()</c>) or only relays events
    /// to its inbox (a facade).
    /// </summary>
    public interface IDurableModuleDeclaration : IModuleBuilder<IDurableModuleDeclaration>
    {
        /// <summary>
        /// Queues a callback that registers the module's infrastructure (database, queues) in its
        /// container. Like every callback of a declaration, it runs in every process that knows the
        /// module, facades included, so it must not depend on the module's own services.
        /// </summary>
        /// <param name="configure">Configures the module's service collection, given the module and the host's root service provider.</param>
        /// <returns>The same builder, for chaining.</returns>
        IDurableModuleDeclaration ConfigureInfrastructure(Action<IServiceCollection, IModularModule, IServiceProvider> configure);
    }
}
