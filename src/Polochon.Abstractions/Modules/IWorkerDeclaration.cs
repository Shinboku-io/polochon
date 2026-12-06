using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;

namespace Polochon.Abstractions.Modules
{
    /// <summary>
    /// The start of a module's worker inbox declaration (<c>m.WithWorker(w => ...)</c>): it ends by
    /// choosing the worker inbox, which must be durable and turns it into an
    /// <see cref="IDurableWorkerDeclaration"/>. A worker message waits there for a Worker process, which may
    /// not be running yet, so the worker inbox cannot be volatile.
    /// </summary>
    /// <remarks>
    /// Messaging packages add their worker inbox as an extension method returning an
    /// <see cref="IDurableWorkerDeclaration"/>, e.g. <c>w.WithAzureQueueInbox(options)</c>. The worker inbox
    /// and its poison queue are registered in the module's container as keyed services
    /// (<see cref="PolochonQueueKeys.Worker"/>).
    /// </remarks>
    public interface IWorkerDeclaration
    {
        /// <summary>The module whose worker inbox is declared: the type given to <c>Declare</c>.</summary>
        Type ModuleType { get; }

        /// <summary>
        /// Queues a callback that registers the worker inbox pair's infrastructure in the module's container,
        /// e.g. its poison queue, as a keyed <see cref="IPoisonQueue"/> (<see cref="PolochonQueueKeys.Worker"/>).
        /// Like every callback of a declaration, it runs in every process that knows the module, facades
        /// included, so it must not depend on the module's own services.
        /// </summary>
        /// <param name="configure">Configures the module's service collection, given the module and the host's root service provider.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <c>null</c>.</exception>
        IWorkerDeclaration ConfigureInfrastructure(Action<IServiceCollection, IModularModule, IServiceProvider> configure);

        /// <summary>
        /// Gives the module a durable worker inbox of its own making.
        /// </summary>
        /// <remarks>
        /// The worker inbox dead-letters through the worker poison queue: the keyed
        /// <see cref="IPoisonQueue"/> (<see cref="PolochonQueueKeys.Worker"/>) of the module's container, an
        /// in-memory one until <see cref="ConfigureInfrastructure"/> registers a durable one of the same
        /// technology. The module fails at startup while its worker inbox or worker poison queue is an
        /// in-memory one.
        /// </remarks>
        /// <param name="inbox">Creates the worker inbox from the module's service provider.</param>
        /// <returns>The worker declaration, now durable.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="inbox"/> is <c>null</c>.</exception>
        IDurableWorkerDeclaration WithDurableInbox(Func<IServiceProvider, IInbox> inbox);
    }

    /// <summary>
    /// A module's worker inbox declaration once its durable worker inbox is chosen (see
    /// <see cref="IWorkerDeclaration"/>): what the callback given to <see cref="IModuleDeclaration.WithWorker"/>
    /// returns.
    /// </summary>
    public interface IDurableWorkerDeclaration
    {
        /// <summary>The module whose worker inbox is declared: the type given to <c>Declare</c>.</summary>
        Type ModuleType { get; }

        /// <summary>
        /// Queues a callback that registers more of the worker inbox pair's infrastructure in the module's
        /// container - see <see cref="IWorkerDeclaration.ConfigureInfrastructure"/>.
        /// </summary>
        /// <param name="configure">Configures the module's service collection, given the module and the host's root service provider.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <c>null</c>.</exception>
        IDurableWorkerDeclaration ConfigureInfrastructure(Action<IServiceCollection, IModularModule, IServiceProvider> configure);
    }
}
