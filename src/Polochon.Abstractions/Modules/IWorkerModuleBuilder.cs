using Microsoft.Extensions.DependencyInjection;

namespace Polochon.Abstractions.Modules
{
    /// <summary>
    /// Configures a module this process runs as a Worker (<c>p.Worker&lt;TModule&gt;(w => ...)</c>): what
    /// applies only where the module's worker inbox is processed, such as its options and feature management.
    /// </summary>
    /// <remarks>
    /// A Worker processes the module's worker inbox only, never its inbox: by default once per request
    /// (<c>host.RunWorkerAsync()</c>), or until the process stops when continuous processing is turned on
    /// (<c>w.WithContinuousProcessing()</c>). Its module is built fully, with its worker-only services (the
    /// module's <c>ConfigureWorkerServices</c>) and its worker message handlers, which no Host registers. The
    /// module must be declared with a worker inbox (<see cref="IModuleDeclaration.WithWorker"/>), and cannot
    /// also run as a Host in the same process: workers run apart from the processes serving requests.
    /// </remarks>
    public interface IWorkerModuleBuilder : IModuleBuilder<IWorkerModuleBuilder>
    {
        /// <summary>
        /// Queues a callback that configures the module's isolated service collection, with full
        /// access: it runs only where the module runs as a Worker, after the declaration's callbacks.
        /// </summary>
        /// <param name="configure">Configures the module's service collection, given the module and the host's root service provider.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <c>null</c>.</exception>
        IWorkerModuleBuilder ConfigureModule(Action<IServiceCollection, IModularModule, IServiceProvider> configure);
    }
}
