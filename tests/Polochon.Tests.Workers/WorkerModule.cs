using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Results;
using Polochon.Mediation;
using Polochon.Modules;

namespace Polochon.Tests.Workers
{
    /// <summary>
    /// A module with a worker: it maps <see cref="WorkRequested"/>, an integration event, to
    /// <see cref="DoWork"/>, a worker message its Worker handles with <see cref="WorkLog"/>, a service only
    /// its Worker registers. Its pipeline behavior and validator record what they see in <see cref="PipelineTrace"/>.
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
        protected override void ConfigureAdditionalServices(IServiceCollection services)
        {
            _ = services.AddSingleton<PipelineTrace>();
            _ = services.AddPipelineBehavior(typeof(TracingBehavior<,>));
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
    /// <param name="Payload">
    /// What to do: <c>boom</c> throws, <c>poison</c> throws a <see cref="PoisonMessageException"/>, <c>busy</c>
    /// reports a failure, <c>invalid-result</c> reports a validation failure, and <see cref="DoWorkValidator"/>
    /// rejects <c>invalid</c>.
    /// </param>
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

    /// <summary>
    /// Handles <see cref="DoWork"/>: records it, throws on <c>boom</c> and <c>poison</c>, reports a failure on
    /// <c>busy</c> and a validation failure on <c>invalid-result</c>.
    /// </summary>
    public sealed class DoWorkHandler : IWorkerMessageHandler<DoWork>
    {
        /// <summary>The failure reported for <c>busy</c>: not a validation failure, so the message is retried.</summary>
        public static readonly ResultCode Busy = new() { Code = -100, Status = "BUSY" };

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
        public ValueTask<CommandResult> HandleAsync(DoWork message, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(message);

            return message.Payload switch
            {
                "boom" => throw new InvalidOperationException("Simulated worker failure."),
                "poison" => throw new PoisonMessageException("Invalid work."),
                "busy" => ValueTask.FromResult(CommandResult.Failure(Busy)),
                "invalid-result" => ValueTask.FromResult(CommandResult.Failure(ResultCode.ValidationFailed)),
                _ => Record(message.Payload),
            };
        }

        private ValueTask<CommandResult> Record(string payload)
        {
            log.Add(payload, identity.IsInRole(Polochon.Abstractions.Security.SystemIdentity.Role) ? identity.UserPrincipal.Identity?.Name : null);
            return ValueTask.FromResult(CommandResult.Success());
        }
    }

    /// <summary>
    /// Validates <see cref="DoWork"/>: rejects <c>invalid</c>, with a code of its own and no list of failures.
    /// Depends on <see cref="WorkLog"/>, a service only a Worker registers, as the handler does.
    /// </summary>
    public sealed class DoWorkValidator : IMessageValidator<DoWork, CommandResult>
    {
        /// <summary>The code of the rejection.</summary>
        public static readonly ResultCode NotAllowed = new() { Code = -101, Status = "NOT_ALLOWED" };

        private readonly PipelineTrace trace;

        /// <summary>Initializes a new instance of the <see cref="DoWorkValidator"/> class.</summary>
        /// <param name="trace">Where the validation is recorded.</param>
        /// <param name="log">A service only a Worker registers.</param>
        public DoWorkValidator(PipelineTrace trace, WorkLog log)
        {
            ArgumentNullException.ThrowIfNull(log);
            this.trace = trace;
        }

        /// <inheritdoc/>
        public ValueTask ValidateAsync(DoWork request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);

            trace.Add($"validator {request.Payload}");
            return request.Payload == "invalid"
                ? throw new MessageValidationException(NotAllowed, "This work is not allowed.")
                : ValueTask.CompletedTask;
        }
    }

    /// <summary>What the pipeline behaviors and validators of <see cref="WorkerModule"/> saw, in order.</summary>
    public sealed class PipelineTrace
    {
        private readonly ConcurrentQueue<string> entries = new();

        /// <summary>The entries recorded, in order.</summary>
        public IReadOnlyList<string> Entries => [.. entries];

        /// <summary>Records an entry.</summary>
        /// <param name="entry">The entry.</param>
        public void Add(string entry) => entries.Enqueue(entry);
    }

    /// <summary>A pipeline behavior of the application: records every message it sees, and the outcome of a <see cref="CommandResult"/>.</summary>
    /// <typeparam name="TRequest">The type of the request.</typeparam>
    /// <typeparam name="TResponse">The type of the response.</typeparam>
    public sealed class TracingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
        where TRequest : IMessage<TResponse>
    {
        private readonly PipelineTrace trace;

        /// <summary>Initializes a new instance of the <see cref="TracingBehavior{TRequest, TResponse}"/> class.</summary>
        /// <param name="trace">Where the messages are recorded.</param>
        public TracingBehavior(PipelineTrace trace)
        {
            this.trace = trace;
        }

        /// <inheritdoc/>
        public async ValueTask<TResponse> HandleAsync(TRequest request, MessageHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(next);

            trace.Add($"behavior {typeof(TRequest).Name}");
            var response = await next();
            if (response is CommandResult result)
            {
                trace.Add($"result {result.Result.Status}");
            }

            return response;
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
