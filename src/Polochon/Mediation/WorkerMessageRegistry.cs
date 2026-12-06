using System.Collections.Frozen;
using Polochon.Abstractions.Results;

namespace Polochon.Mediation
{
    /// <summary>
    /// The pipelines of a Worker's worker messages, by message type: built once when the module is
    /// initialized as a Worker, frozen for its lifetime. Singleton; absent from a Host's or a facade's container.
    /// </summary>
    internal sealed class WorkerMessageRegistry
    {
        public WorkerMessageRegistry(FrozenDictionary<Type, IMessageHandlerWrapper<CommandResult>> wrappers)
        {
            Wrappers = wrappers;
        }

        /// <summary>Gets the pipeline of each worker message type handled.</summary>
        public FrozenDictionary<Type, IMessageHandlerWrapper<CommandResult>> Wrappers { get; }
    }
}
