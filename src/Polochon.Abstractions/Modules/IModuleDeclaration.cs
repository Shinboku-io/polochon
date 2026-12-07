using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;

namespace Polochon.Abstractions.Modules
{
    /// <summary>
    /// A module's declaration (<c>p.Declare&lt;TModule&gt;(m => ...)</c>): its infrastructure, which every
    /// process that knows the module applies, whether it runs the module (<c>p.Host&lt;TModule&gt;()</c> or
    /// <c>p.Worker&lt;TModule&gt;()</c>) or only relays messages to its queues (a facade).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A module has up to three queue pairs: its outbox and the outbox's error queue, its inbox and the
    /// inbox's poison queue, and, only when <see cref="WithWorker"/> declares it, its worker inbox and the
    /// worker inbox's poison queue. A pair the declaration does not choose is the in-memory one: a module
    /// declared with no inbox and no outbox runs on in-memory queues, like a module that is not declared.
    /// </para>
    /// <para>
    /// Messaging packages add their queue pairs as extension methods, e.g. <c>m.WithAzureQueueInbox(options)</c>
    /// or <c>m.WithSqlServerOutbox&lt;TContext&gt;()</c>.
    /// </para>
    /// </remarks>
    public interface IModuleDeclaration : IModuleBuilder<IModuleDeclaration>
    {
        /// <summary>
        /// Queues a callback that registers the module's infrastructure (database, queues) in its
        /// container. Like every callback of a declaration, it runs in every process that knows the
        /// module, facades included, so it must not depend on the module's own services.
        /// </summary>
        /// <param name="configure">Configures the module's service collection, given the module and the host's root service provider.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <c>null</c>.</exception>
        IModuleDeclaration ConfigureInfrastructure(Action<IServiceCollection, IModularModule, IServiceProvider> configure);

        /// <summary>
        /// Gives the module a durable inbox of its own making, replacing the in-memory one.
        /// </summary>
        /// <remarks>
        /// The inbox dead-letters through the module's <see cref="IPoisonQueue"/>, still the in-memory one:
        /// an inbox and its poison queue are a pair, so register a durable poison queue of the same
        /// technology with <see cref="ConfigureInfrastructure"/> first. The module fails at startup when its
        /// inbox is durable and its poison queue is the in-memory one.
        /// </remarks>
        /// <param name="inbox">Creates the inbox from the module's service provider.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="inbox"/> is <c>null</c>.</exception>
        IModuleDeclaration WithDurableInbox(Func<IServiceProvider, IInbox> inbox);

        /// <summary>
        /// Declares the module's worker inbox pair: the worker inbox, where the module sends itself
        /// <see cref="IWorkerMessage"/>s through its outbox, and the worker inbox's poison queue. Only a
        /// module declared with a worker inbox can run as a Worker (<c>p.Worker&lt;TModule&gt;()</c>), and
        /// send worker messages.
        /// </summary>
        /// <remarks>
        /// The worker inbox pair is always durable: <paramref name="configure"/> must choose a durable worker
        /// inbox, e.g. <c>w => w.WithAzureQueueInbox(options)</c>. In the module's container, the pair is
        /// registered as keyed services (<see cref="PolochonQueueKeys.Worker"/>) of the usual contracts:
        /// <see cref="IInbox"/>, <see cref="IInboxMonitor"/>, <see cref="IPoisonQueue"/> and
        /// <see cref="IPoisonQueueMonitor"/>.
        /// </remarks>
        /// <param name="configure">Chooses the worker inbox, ending with a durable one.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The module's worker inbox is already declared.</exception>
        IModuleDeclaration WithWorker(Func<IWorkerDeclaration, IDurableWorkerDeclaration> configure);
    }
}
