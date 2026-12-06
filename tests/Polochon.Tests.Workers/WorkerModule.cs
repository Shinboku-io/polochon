using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Modules;

namespace Polochon.Tests.Workers
{
    /// <summary>
    /// A module with a worker: it maps <see cref="WorkRequested"/>, an integration event, to
    /// <see cref="DoWork"/>, a worker message its Worker handles with <see cref="WorkLog"/>, a service only
    /// its Worker registers.
    /// </summary>
    public class WorkerModule : ModuleBase
    {
        /// <summary>The module's name.</summary>
        public const string ModuleName = "worker-module";

        /// <summary>Initializes a new instance of the <see cref="WorkerModule"/> class.</summary>
        public WorkerModule()
            : this(ModuleName)
        {
        }

        /// <summary>Initializes a new instance of the <see cref="WorkerModule"/> class, with another name.</summary>
        /// <param name="moduleName">The module's name.</param>
        protected WorkerModule(string moduleName)
            : base(moduleName, [typeof(WorkerModule).Assembly])
        {
        }

        /// <inheritdoc/>
        protected override void ConfigureWorkerServices(IServiceCollection services)
            => services.AddSingleton<WorkLog>();
    }

    /// <summary>An integration event asking for work, which <see cref="WorkerModule"/> maps to <see cref="DoWork"/>.</summary>
    /// <param name="Payload">What to do: <c>boom</c> fails, <c>poison</c> is invalid.</param>
    public sealed record WorkRequested(string Payload) : IIntegrationEvent
    {
        /// <inheritdoc/>
        public Guid Id { get; init; } = Guid.NewGuid();

        /// <inheritdoc/>
        public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    }

    /// <summary>The worker message of <see cref="WorkerModule"/>.</summary>
    /// <param name="Payload">What to do: <c>boom</c> fails, <c>poison</c> is invalid.</param>
    public sealed record DoWork(string Payload) : IWorkerMessage;

    /// <summary>The work done by the Worker: a service only a Worker registers.</summary>
    public sealed class WorkLog
    {
        private readonly ConcurrentQueue<string> done = new();

        /// <summary>The payloads handled, in order.</summary>
        public IReadOnlyList<string> Done => [.. done];

        /// <summary>The name of the system identity the last message was handled as, or <c>null</c> when it was not the system identity.</summary>
        public string? HandledAs { get; private set; }

        /// <summary>Records a payload handled.</summary>
        /// <param name="payload">The payload.</param>
        /// <param name="user">The name of the system identity handling it, if any.</param>
        public void Add(string payload, string? user)
        {
            done.Enqueue(payload);
            HandledAs = user;
        }
    }

    /// <summary>Handles <see cref="DoWork"/>: records it, fails on <c>boom</c>, rejects <c>poison</c>.</summary>
    public sealed class DoWorkHandler : IWorkerMessageHandler<DoWork>
    {
        private readonly WorkLog log;
        private readonly Polochon.Abstractions.Security.IUserIdentityProvider identity;

        /// <summary>Initializes a new instance of the <see cref="DoWorkHandler"/> class.</summary>
        /// <param name="log">Where the work done is recorded.</param>
        /// <param name="identity">Who the message is handled as.</param>
        public DoWorkHandler(WorkLog log, Polochon.Abstractions.Security.IUserIdentityProvider identity)
        {
            this.log = log;
            this.identity = identity;
        }

        /// <inheritdoc/>
        public ValueTask HandleAsync(DoWork message, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);

            return message.Payload switch
            {
                "boom" => throw new InvalidOperationException("Simulated worker failure."),
                "poison" => throw new PoisonMessageException("Invalid work."),
                _ => Record(message.Payload),
            };
        }

        private ValueTask Record(string payload)
        {
            log.Add(payload, identity.IsInRole(Polochon.Abstractions.Security.SystemIdentity.Role) ? identity.UserPrincipal.Identity?.Name : null);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Maps <see cref="WorkRequested"/> to <see cref="DoWork"/>, sent to the module's worker inbox.</summary>
    public sealed class WorkRequestedToDoWork : IntegrationEventToWorkerMessageHandler<WorkRequested, DoWork>
    {
        /// <summary>Initializes a new instance of the <see cref="WorkRequestedToDoWork"/> class.</summary>
        /// <param name="sender">Sends the worker message.</param>
        public WorkRequestedToDoWork(IWorkerMessageSender sender)
            : base(sender)
        {
        }

        /// <inheritdoc/>
        protected override DoWork Map(WorkRequested integrationEvent)
        {
            ArgumentNullException.ThrowIfNull(integrationEvent);
            return new DoWork(integrationEvent.Payload);
        }
    }

    /// <summary>A query of <see cref="WorkerModule"/>, handled where it runs as a Host or a Worker.</summary>
    /// <param name="Value">A value echoed back.</param>
    public sealed record EchoQuery(string Value) : IQuery<string>;

    /// <summary>Handles <see cref="EchoQuery"/>.</summary>
    public sealed class EchoQueryHandler : IQueryHandler<EchoQuery, string>
    {
        /// <inheritdoc/>
        public ValueTask<string> HandleAsync(EchoQuery request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return ValueTask.FromResult(request.Value);
        }
    }
}
