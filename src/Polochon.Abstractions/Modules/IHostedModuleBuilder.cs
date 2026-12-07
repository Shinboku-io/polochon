using Microsoft.Extensions.DependencyInjection;

namespace Polochon.Abstractions.Modules
{
    /// <summary>
    /// Configures a module this process runs as a Host (<c>p.Host&lt;TModule&gt;(h => ...)</c>): what applies
    /// only where the module runs, such as its options, feature management and inbox processing.
    /// </summary>
    /// <remarks>
    /// A Host handles the module's commands and queries, and processes its inbox: a message pump reads it
    /// until the process stops, unless it is turned off (<c>h.WithoutInboxProcessing()</c>). A Host never
    /// processes the module's worker inbox (see <see cref="IWorkerModuleBuilder"/>). A declared module gets
    /// its infrastructure (inbox, outbox, queues, database) from its declaration; only a local module, hosted
    /// without being declared, gets it here.
    /// </remarks>
    public interface IHostedModuleBuilder : IModuleBuilder<IHostedModuleBuilder>
    {
        /// <summary>
        /// Queues a callback that configures the module's isolated service collection, with full
        /// access: it runs only where the module runs, after the declaration's callbacks.
        /// </summary>
        /// <param name="configure">Configures the module's service collection, given the module and the host's root service provider.</param>
        /// <returns>The same builder, for chaining.</returns>
        IHostedModuleBuilder ConfigureModule(Action<IServiceCollection, IModularModule, IServiceProvider> configure);
    }
}
