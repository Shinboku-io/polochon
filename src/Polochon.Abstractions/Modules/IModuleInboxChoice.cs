using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;

namespace Polochon.Abstractions.Modules
{
    /// <summary>
    /// The start of a module's declaration (<c>p.Declare&lt;TModule&gt;(m => ...)</c>): it ends by
    /// choosing the module's durable inbox, which turns it into an <see cref="IDurableModuleDeclaration"/>.
    /// A declared module is reached from other processes through that inbox, so it cannot be volatile.
    /// </summary>
    /// <remarks>
    /// Messaging packages add their inbox as an extension method returning an
    /// <see cref="IDurableModuleDeclaration"/>, e.g. <c>m.WithAzureQueueInbox(options)</c>.
    /// </remarks>
    public interface IModuleInboxChoice : IModuleBuilder<IModuleInboxChoice>
    {
        /// <summary>
        /// Queues a callback that registers the module's infrastructure (database, queues) in its
        /// container. Like every callback of a declaration, it runs in every process that knows the
        /// module, facades included, so it must not depend on the module's own services.
        /// </summary>
        /// <param name="configure">Configures the module's service collection, given the module and the host's root service provider.</param>
        /// <returns>The same builder, for chaining.</returns>
        IModuleInboxChoice ConfigureInfrastructure(Action<IServiceCollection, IModularModule, IServiceProvider> configure);

        /// <summary>
        /// Gives the module a durable inbox of its own making, replacing the in-memory one.
        /// </summary>
        /// <remarks>
        /// The inbox dead-letters through the module's <see cref="IPoisonQueue"/>, still the
        /// in-memory one: an inbox and its poison queue are a pair, so register a durable poison
        /// queue of the same technology with <see cref="ConfigureInfrastructure"/> first.
        /// </remarks>
        /// <param name="inbox">Creates the inbox from the module's service provider.</param>
        /// <returns>The declaration, now durable.</returns>
        IDurableModuleDeclaration WithDurableInbox(Func<IServiceProvider, IInbox> inbox);
    }
}
