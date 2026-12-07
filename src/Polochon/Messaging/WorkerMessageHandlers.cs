using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Results;
using Polochon.Mediation;

namespace Polochon.Messaging
{
    /// <summary>
    /// Finds a module's worker message handlers (<see cref="IWorkerMessageHandler{TMessage}"/>) and validators
    /// among its types, checks each worker message type has one handler, and registers them - in Worker mode
    /// only - with the pipeline each message goes through (<see cref="WorkerMessageRegistry"/>).
    /// </summary>
    internal static class WorkerMessageHandlers
    {
        /// <summary>The worker message types handled by the concrete handlers among <paramref name="types"/>.</summary>
        public static IEnumerable<(Type Message, Type Service, Type Handler)> Find(IEnumerable<Type> types)
        {
            foreach (var type in types)
            {
                if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters)
                {
                    continue;
                }

                foreach (var iface in type.GetInterfaces().Where(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IWorkerMessageHandler<>)))
                {
                    yield return (iface.GetGenericArguments()[0], iface, type);
                }
            }
        }

        /// <summary>
        /// Throws when a worker message type has several handlers among <paramref name="types"/>: like a command,
        /// a worker message has exactly one handler, whose result settles it.
        /// </summary>
        /// <param name="moduleName">The module whose types these are, for the message.</param>
        /// <param name="types">The module's types.</param>
        /// <exception cref="InvalidOperationException">A worker message type has several handlers.</exception>
        public static void ThrowIfSeveralHandlers(string moduleName, IEnumerable<Type> types)
        {
            var several = Find(types).GroupBy(x => x.Message).FirstOrDefault(x => x.Count() > 1);
            if (several is not null)
            {
                var handlers = string.Join(", ", several.Select(x => x.Handler.FullName).Order(StringComparer.Ordinal));
                throw new InvalidOperationException(
                    $"Module '{moduleName}' has several handlers for the worker message {several.Key.Name}: {handlers}. A worker message has exactly one handler, like a command: keep one.");
            }
        }

        /// <summary>
        /// Registers every worker message handler among <paramref name="types"/>, scoped, as its handler interface;
        /// the validators of worker messages; and the pipeline of each worker message type handled.
        /// </summary>
        public static void Register(IServiceCollection services, IEnumerable<Type> types)
        {
            var candidates = types.ToList();
            var wrappers = new Dictionary<Type, IMessageHandlerWrapper<CommandResult>>();
            foreach (var (message, service, handler) in Find(candidates))
            {
                _ = services.AddScoped(service, handler);
                wrappers[message] = (IMessageHandlerWrapper<CommandResult>)Activator.CreateInstance(typeof(WorkerMessageHandlerWrapper<>).MakeGenericType(message))!;
            }

            // The other validators are registered by the module's dispatcher, in every mode.
            foreach (var type in candidates.Where(x => !x.IsAbstract && !x.IsInterface && !x.ContainsGenericParameters))
            {
                foreach (var iface in type.GetInterfaces().Where(IsWorkerMessageValidator))
                {
                    _ = services.AddScoped(iface, type);
                }
            }

            _ = services.AddSingleton(new WorkerMessageRegistry(wrappers.ToFrozenDictionary()));
        }

        private static bool IsWorkerMessageValidator(Type iface)
            => iface.IsGenericType
                && iface.GetGenericTypeDefinition() == typeof(IMessageValidator<,>)
                && typeof(IWorkerMessage).IsAssignableFrom(iface.GetGenericArguments()[0]);
    }
}
