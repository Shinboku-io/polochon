using System.Collections.Frozen;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Mediation
{
    /// <summary>
    /// The integration events, worker messages, commands and queries a module's handlers handle, read
    /// from its types without registering (nor building) any handler: what a facade knows of its module,
    /// and what every module knows of its worker messages, whose handlers only a Worker registers.
    /// </summary>
    internal sealed class HandledMessageTypes
    {
        private HandledMessageTypes(FrozenSet<Type> events, FrozenSet<Type> workerMessages, FrozenSet<Type> commands, FrozenSet<Type> queries)
        {
            Events = events;
            WorkerMessages = workerMessages;
            Commands = commands;
            Queries = queries;
        }

        /// <summary>The integration event types a notification handler handles.</summary>
        public FrozenSet<Type> Events { get; }

        /// <summary>The worker message types a worker message handler handles.</summary>
        public FrozenSet<Type> WorkerMessages { get; }

        /// <summary>The command types a command handler handles.</summary>
        public FrozenSet<Type> Commands { get; }

        /// <summary>The query types a query handler handles.</summary>
        public FrozenSet<Type> Queries { get; }

        /// <summary>Reads the message types handled by the concrete handlers among <paramref name="types"/>.</summary>
        public static HandledMessageTypes Scan(IEnumerable<Type> types)
        {
            var events = new HashSet<Type>();
            var workerMessages = new HashSet<Type>();
            var commands = new HashSet<Type>();
            var queries = new HashSet<Type>();

            foreach (var type in types)
            {
                if (type.IsAbstract || type.IsInterface)
                {
                    continue;
                }

                foreach (var iface in type.GetInterfaces().Where(x => x.IsGenericType))
                {
                    var definition = iface.GetGenericTypeDefinition();
                    var message = iface.GetGenericArguments()[0];

                    if (definition == typeof(INotificationHandler<>) && typeof(IIntegrationEvent).IsAssignableFrom(message))
                    {
                        _ = events.Add(message);
                    }
                    else if (definition == typeof(IWorkerMessageHandler<>))
                    {
                        _ = workerMessages.Add(message);
                    }
                    else if (definition == typeof(ICommandHandler<,>))
                    {
                        _ = commands.Add(message);
                    }
                    else if (definition == typeof(IQueryHandler<,>))
                    {
                        _ = queries.Add(message);
                    }
                }
            }

            return new HandledMessageTypes(events.ToFrozenSet(), workerMessages.ToFrozenSet(), commands.ToFrozenSet(), queries.ToFrozenSet());
        }
    }
}
