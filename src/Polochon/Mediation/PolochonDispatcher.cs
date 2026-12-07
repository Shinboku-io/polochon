using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Results;

namespace Polochon.Mediation
{
    /// <inheritdoc />
    internal sealed class PolochonDispatcher : IPolochonDispatcher
    {
        private readonly IServiceProvider provider;

        private readonly DispatcherRegistry registry;

        public PolochonDispatcher(
            IServiceProvider provider,
            DispatcherRegistry registry)
        {
            this.provider = provider;
            this.registry = registry;
        }

        /// <inheritdoc/>
        public async ValueTask<TResponse> SendQueryAsync<TResponse>(IQuery<TResponse> query, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(query);

            if (!registry.QueryWrappers.TryGetValue(query.GetType(), out var wrapper))
            {
                throw new InvalidOperationException(
                    $"No handler registered for request type '{query.GetType().FullName}'.");
            }

            // Reference-type cast - cheap, no boxing.
            return await ((IMessageHandlerWrapper<TResponse>)wrapper).HandleAsync(query, provider, cancellationToken);
        }

        /// <inheritdoc/>
        public async ValueTask<TResponse> SendCommandAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);

            if (!registry.CommandWrappers.TryGetValue(command.GetType(), out var wrapper))
            {
                throw new InvalidOperationException(
                    $"No handler registered for request type '{command.GetType().FullName}'.");
            }

            // Reference-type cast - cheap, no boxing.
            return await ((IMessageHandlerWrapper<TResponse>)wrapper).HandleAsync(command, provider, cancellationToken);
        }

        /// <summary>
        /// Handles a worker message read from the module's worker inbox through the same pipeline as a command:
        /// the module's pipeline behaviors and validators, then the message's one handler. Only a Worker
        /// registers them (see <see cref="WorkerMessageRegistry"/>).
        /// </summary>
        /// <param name="message">The worker message.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handler's result, or <c>null</c> when no handler of the message's type is registered here.</returns>
        internal async ValueTask<CommandResult?> SendWorkerMessageAsync(IWorkerMessage message, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);

            if (provider.GetService<WorkerMessageRegistry>() is not { } workers
                || !workers.Wrappers.TryGetValue(message.GetType(), out var wrapper))
            {
                return null;
            }

            return await wrapper.HandleAsync(message, provider, cancellationToken);
        }
    }
}
