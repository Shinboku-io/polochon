using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Modules;
using Polochon.Modules;
using Xunit;

namespace Polochon.Tests.Modules
{
    /// <summary>
    /// Tests that every query/command sent to a module is handled in a DI scope of its own, so
    /// scoped services (unit of work, DbContext...) are never shared between two messages - while a
    /// message a handler sends through its injected dispatcher stays in the sender's scope.
    /// </summary>
    public sealed class ModuleScopeTests : IAsyncLifetime
    {
        private readonly ScopeModule module = new();

        /// <summary>Initializes the module before each test.</summary>
        public async ValueTask InitializeAsync() => await module.InitializeAsync();

        /// <summary>Disposes the module after each test.</summary>
        public async ValueTask DisposeAsync() => await module.DisposeAsync();

        /// <summary>Each command gets its own scope.</summary>
        [Fact(DisplayName = "Each command gets its own scope")]
        public async Task EachCommandGetsItsOwnScope()
        {
            IModularModule module = this.module;

            var first = await module.SendCommandAsync(new ProbeScope());
            var second = await module.SendCommandAsync(new ProbeScope());

            Assert.NotEqual(first.ScopeId, second.ScopeId);
        }

        /// <summary>Each query gets its own scope.</summary>
        [Fact(DisplayName = "Each query gets its own scope")]
        public async Task EachQueryGetsItsOwnScope()
        {
            IModularModule module = this.module;

            var first = await module.SendQueryAsync(new ProbeQueryScope());
            var second = await module.SendQueryAsync(new ProbeQueryScope());

            Assert.NotEqual(first.ScopeId, second.ScopeId);
        }

        /// <summary>The scope is disposed once the command completes.</summary>
        [Fact(DisplayName = "The scope is disposed once the command completes")]
        public async Task ScopeIsDisposedAfterCommand()
        {
            IModularModule module = this.module;

            var probe = await module.SendCommandAsync(new ProbeScope());

            Assert.True(probe.Disposed);
        }

        /// <summary>A command sent from a handler stays in the sender's scope.</summary>
        [Fact(DisplayName = "A command sent from a handler stays in the sender's scope")]
        public async Task NestedCommandSharesTheScope()
        {
            IModularModule module = this.module;

            var (outer, inner) = await module.SendCommandAsync(new ProbeNestedScope());

            Assert.Equal(outer.ScopeId, inner.ScopeId);
        }

        /// <summary>Scoped service recording which scope it belongs to.</summary>
        public sealed class ScopeProbe : IDisposable
        {
            /// <summary>Gets the identifier of the scope this probe was created in.</summary>
            public Guid ScopeId { get; } = Guid.NewGuid();

            /// <summary>Gets a value indicating whether the probe's scope was disposed.</summary>
            public bool Disposed { get; private set; }

            /// <inheritdoc/>
            public void Dispose() => Disposed = true;
        }

        /// <summary>Command returning the probe of the scope it is handled in.</summary>
        public sealed record ProbeScope : ICommand<ScopeProbe>;

        /// <summary>Query returning the probe of the scope it is handled in.</summary>
        public sealed record ProbeQueryScope : IQuery<ScopeProbe>;

        /// <summary>Command returning its own probe and that of a command it sends from its handler.</summary>
        public sealed record ProbeNestedScope : ICommand<(ScopeProbe Outer, ScopeProbe Inner)>;

        /// <summary>Handles <see cref="ProbeScope"/>.</summary>
        public sealed class ProbeScopeHandler : ICommandHandler<ProbeScope, ScopeProbe>
        {
            private readonly ScopeProbe probe;

            /// <summary>Initializes a new instance of the <see cref="ProbeScopeHandler"/> class.</summary>
            /// <param name="probe">The probe of the handling scope.</param>
            public ProbeScopeHandler(ScopeProbe probe)
            {
                this.probe = probe;
            }

            /// <inheritdoc/>
            public ValueTask<ScopeProbe> HandleAsync(ProbeScope command, CancellationToken cancellationToken = default)
                => ValueTask.FromResult(probe);
        }

        /// <summary>Handles <see cref="ProbeQueryScope"/>.</summary>
        public sealed class ProbeQueryScopeHandler : IQueryHandler<ProbeQueryScope, ScopeProbe>
        {
            private readonly ScopeProbe probe;

            /// <summary>Initializes a new instance of the <see cref="ProbeQueryScopeHandler"/> class.</summary>
            /// <param name="probe">The probe of the handling scope.</param>
            public ProbeQueryScopeHandler(ScopeProbe probe)
            {
                this.probe = probe;
            }

            /// <inheritdoc/>
            public ValueTask<ScopeProbe> HandleAsync(ProbeQueryScope query, CancellationToken cancellationToken)
                => ValueTask.FromResult(probe);
        }

        /// <summary>Handles <see cref="ProbeNestedScope"/> by sending a <see cref="ProbeScope"/>.</summary>
        public sealed class ProbeNestedScopeHandler : ICommandHandler<ProbeNestedScope, (ScopeProbe Outer, ScopeProbe Inner)>
        {
            private readonly ScopeProbe probe;
            private readonly IPolochonDispatcher dispatcher;

            /// <summary>Initializes a new instance of the <see cref="ProbeNestedScopeHandler"/> class.</summary>
            /// <param name="probe">The probe of the handling scope.</param>
            /// <param name="dispatcher">The dispatcher the nested command is sent through.</param>
            public ProbeNestedScopeHandler(ScopeProbe probe, IPolochonDispatcher dispatcher)
            {
                this.probe = probe;
                this.dispatcher = dispatcher;
            }

            /// <inheritdoc/>
            public async ValueTask<(ScopeProbe Outer, ScopeProbe Inner)> HandleAsync(ProbeNestedScope command, CancellationToken cancellationToken = default)
                => (probe, await dispatcher.SendCommandAsync(new ProbeScope(), cancellationToken));
        }

        private sealed class ScopeModule : ModuleBase
        {
            public ScopeModule()
                : base("ScopeModule", [typeof(ScopeModule).Assembly])
            {
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
                => services.AddScoped<ScopeProbe>();
        }
    }
}
