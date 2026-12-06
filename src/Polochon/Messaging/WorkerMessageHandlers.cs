using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging
{
    /// <summary>
    /// Finds a module's worker message handlers (<see cref="IWorkerMessageHandler{TMessage}"/>) among its
    /// types, registers them - in Worker mode only - and invokes them for a worker message.
    /// </summary>
    internal static class WorkerMessageHandlers
    {
        private static readonly MethodInfo InvokeDefinition = typeof(WorkerMessageHandlers).GetMethod(nameof(InvokeAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

        private static readonly ConcurrentDictionary<Type, Func<IServiceProvider, IWorkerMessage, CancellationToken, ValueTask<bool>>> Invokers = new();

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

        /// <summary>Registers every worker message handler among <paramref name="types"/>, scoped, as its handler interfaces.</summary>
        public static void Register(IServiceCollection services, IEnumerable<Type> types)
        {
            foreach (var (_, service, handler) in Find(types))
            {
                _ = services.AddScoped(service, handler);
            }
        }

        /// <summary>
        /// Hands <paramref name="message"/> to every handler of its type registered in <paramref name="services"/>,
        /// one after the other. Returns <c>false</c> when none is registered.
        /// </summary>
        public static ValueTask<bool> HandleAsync(IServiceProvider services, IWorkerMessage message, CancellationToken cancellationToken)
            => Invokers.GetOrAdd(
                message.GetType(),
                static type => InvokeDefinition.MakeGenericMethod(type).CreateDelegate<Func<IServiceProvider, IWorkerMessage, CancellationToken, ValueTask<bool>>>())(services, message, cancellationToken);

        private static async ValueTask<bool> InvokeAsync<TMessage>(IServiceProvider services, IWorkerMessage message, CancellationToken cancellationToken)
            where TMessage : IWorkerMessage
        {
            var handlers = services.GetServices<IWorkerMessageHandler<TMessage>>().ToList();
            foreach (var handler in handlers)
            {
                await handler.HandleAsync((TMessage)message, cancellationToken);
            }

            return handlers.Count > 0;
        }
    }
}
