using Microsoft.Extensions.DependencyInjection;

namespace Polochon.Abstractions.Modules
{
    /// <summary>
    /// What every module builder of <c>AddPolochon(p => ...)</c> offers: a module's declaration
    /// (<c>p.Declare&lt;TModule&gt;(...)</c>) and the configuration of a module run in this process
    /// (<c>p.Host&lt;TModule&gt;(...)</c>, <c>p.Worker&lt;TModule&gt;(...)</c>). Polochon extension packages
    /// valid in every place (e.g. <c>WithSerilog</c>, <c>WithOpenTelemetry</c>) extend this interface.
    /// </summary>
    /// <remarks>
    /// <typeparamref name="TSelf"/> is the builder's own interface, so an extension method returns the
    /// builder it was called on and the chain keeps its specific methods, e.g.
    /// <c>m.WithSerilog().WithAzureQueueInbox(options)</c> on a declaration.
    /// </remarks>
    /// <typeparam name="TSelf">The builder's own interface.</typeparam>
    public interface IModuleBuilder<out TSelf>
        where TSelf : IModuleBuilder<TSelf>
    {
        /// <summary>
        /// The module this builder configures: the type given to <c>Declare</c>, <c>Host</c> or <c>Worker</c>.
        /// </summary>
        Type ModuleType { get; }

        /// <summary>
        /// Queues a callback that configures the module's isolated service collection, given the
        /// module and the host's root <see cref="IServiceProvider"/>. On a declaration, it runs in
        /// every process that knows the module, run or as a facade; on a Host or a Worker, only where the
        /// module runs, after the declaration's callbacks. Callbacks run in registration order, after
        /// the module's own <c>ConfigureAdditionalServices</c>, before its provider is built.
        /// </summary>
        /// <remarks>
        /// The host's provider lets an extension bridge one host-owned service into the module's
        /// container (e.g. <c>WithFeatureManagement</c> forwarding the host's feature definitions).
        /// Keep what is taken from it narrow: the module container is isolated on purpose.
        /// </remarks>
        /// <param name="configure">Configures the module's service collection, given the module and the host's root service provider.</param>
        /// <returns>The same builder, for chaining.</returns>
        TSelf Configure(Action<IServiceCollection, IModularModule, IServiceProvider> configure);

        /// <summary>
        /// Registers services directly into the host's own service collection, not the module's
        /// container: for a host-level component tied to this module, such as a hosted service.
        /// Runs immediately, while <c>AddPolochon</c> runs.
        /// </summary>
        /// <param name="configure">Configures the host's service collection.</param>
        /// <returns>The same builder, for chaining.</returns>
        TSelf ConfigureHostServices(Action<IServiceCollection> configure);
    }
}
