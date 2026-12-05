using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Modules;
using System.Collections.Concurrent;

namespace Polochon.Mediation
{
    internal class PolochonRouter : IPolochonDispatcher
    {
        private readonly ConcurrentDictionary<Type, IModularModule> moduleMapping = new ConcurrentDictionary<Type, IModularModule>();

        private readonly List<IModularModule> modules = [];

        public PolochonRouter(IEnumerable<IModularModule> modules)
        {
            this.modules.AddRange(modules);
        }

        public ValueTask<TResponse> SendCommandAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default)
        {
            if (command is IQueueAdministrationRequest administration)
            {
                return ModuleNamed(administration).SendCommandAsync(command, cancellationToken);
            }

            // Already found
            if (moduleMapping.TryGetValue(command.GetType(), out var module))
            {
                return module.SendCommandAsync(command, cancellationToken);
            }

            // find mapping
            var foundModule = modules.FirstOrDefault(m => m.CanHandleCommand(command));

            if (foundModule != null)
            {
                _ = moduleMapping.AddOrUpdate(command.GetType(), foundModule, (key, oldValue) => foundModule);
                return foundModule.SendCommandAsync(command, cancellationToken);
            }

            throw NotHandled("command", command.GetType());
        }

        public ValueTask<TResponse> SendQueryAsync<TResponse>(IQuery<TResponse> query, CancellationToken cancellationToken = default)
        {
            if (query is IQueueAdministrationRequest administration)
            {
                return ModuleNamed(administration).SendQueryAsync(query, cancellationToken);
            }

            // Already found
            if (moduleMapping.TryGetValue(query.GetType(), out var module))
            {
                return module.SendQueryAsync(query, cancellationToken);
            }

            // find mapping
            var foundModule = modules.FirstOrDefault(m => m.CanHandleQuery(query));

            if (foundModule != null)
            {
                _ = moduleMapping.AddOrUpdate(query.GetType(), foundModule, (key, oldValue) => foundModule);
                return foundModule.SendQueryAsync(query, cancellationToken);
            }

            throw NotHandled("query", query.GetType());
        }

        // Every module handles the queue administration requests: they name the one they are for.
        private IModularModule ModuleNamed(IQueueAdministrationRequest request)
            => modules.FirstOrDefault(m => string.Equals(m.Name, request.Module, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"No module named '{request.Module}' is registered in this process.");

        // A facade's module may declare the handler: say so rather than "no module found".
        private InvalidOperationException NotHandled(string kind, Type messageType)
            => modules.OfType<ModuleBase>().FirstOrDefault(m => m.IsFacadeFor(messageType)) is { } facade
                ? ModuleBase.FacadeException(facade.Name, facade.GetType(), messageType)
                : new InvalidOperationException($"No module found to handle {kind} of type {messageType.Name}");
    }
}