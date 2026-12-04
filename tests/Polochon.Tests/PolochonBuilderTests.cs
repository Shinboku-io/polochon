using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Messaging;
using Polochon.Modules;
using Xunit;

namespace Polochon.Tests
{
    /// <summary>
    /// Tests for <see cref="PolochonBuilder"/>: how <c>AddPolochon(p => ...)</c> registers declared,
    /// hosted and local modules.
    /// </summary>
    public sealed class PolochonBuilderTests
    {
        /// <summary>A module only hosted here is a local module: it runs, with its host's callbacks.</summary>
        [Fact]
        public async Task Host_WithoutDeclare_RunsALocalModuleWithItsHostCallbacks()
        {
            var calls = new List<string>();
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p.Host<AlphaModule>(h => h.ConfigureModule((_, _, _) => calls.Add("host"))));

            await using var provider = services.BuildServiceProvider();
            var module = Assert.IsType<AlphaModule>(provider.GetRequiredService<IModularModule>());
            await module.InitializeAsync();

            Assert.False(module.IsFacade);
            Assert.Equal(["host"], calls);
        }

        /// <summary>
        /// A module declared and hosted runs with its declaration: the declaration's callbacks run
        /// first, then the host's, whatever the order of <c>Declare</c> and <c>Host</c>.
        /// </summary>
        /// <param name="hostFirst">Whether <c>Host</c> is called before <c>Declare</c>.</param>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DeclareAndHost_RunsTheDeclarationCallbacksThenTheHostOnes(bool hostFirst)
        {
            var calls = new List<string>();
            var services = new ServiceCollection();
            _ = services.AddPolochon(p =>
            {
                if (hostFirst)
                {
                    _ = p.Host<AlphaModule>(h => h.ConfigureModule((_, _, _) => calls.Add("host")));
                }

                _ = p.Declare<AlphaModule>(m => m
                    .ConfigureInfrastructure((_, _, _) => calls.Add("declaration: before inbox"))
                    .WithDurableInbox(_ => new DurableInbox())
                    .ConfigureInfrastructure((_, _, _) => calls.Add("declaration: after inbox")));

                if (!hostFirst)
                {
                    _ = p.Host<AlphaModule>(h => h.ConfigureModule((_, _, _) => calls.Add("host")));
                }
            });

            await using var provider = services.BuildServiceProvider();
            var module = Assert.IsType<AlphaModule>(provider.GetRequiredService<IModularModule>());
            await module.InitializeAsync();

            Assert.False(module.IsFacade);
            Assert.Equal(["declaration: before inbox", "declaration: after inbox", "host"], calls);
            _ = Assert.IsType<DurableInbox>(module.GetRequiredService<IInbox>());
        }

        /// <summary>
        /// A module declared but not hosted is a facade: only its declaration's callbacks run, and
        /// its durable inbox is the one the declaration chose.
        /// </summary>
        [Fact]
        public async Task Declare_WithoutHost_MakesAFacadeRunningOnlyTheDeclaration()
        {
            var calls = new List<string>();
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<AlphaModule>(m => m
                    .WithDurableInbox(_ => new DurableInbox())
                    .ConfigureInfrastructure((_, _, _) => calls.Add("declaration"))));

            await using var provider = services.BuildServiceProvider();
            var module = Assert.IsType<AlphaModule>(provider.GetRequiredService<IModularModule>());
            await module.InitializeAsync();

            Assert.True(module.IsFacade);
            Assert.Equal(["declaration"], calls);
            _ = Assert.IsType<DurableInbox>(module.GetRequiredService<IInbox>());
        }

        /// <summary>Every builder callback gets the module and the host's root provider.</summary>
        [Fact]
        public async Task Callbacks_GetTheModuleAndTheHostProvider()
        {
            var seen = new List<(IModularModule Module, IServiceProvider HostServices)>();
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<AlphaModule>(m => m
                    .WithDurableInbox(_ => new DurableInbox())
                    .Configure((_, module, hostServices) => seen.Add((module, hostServices))))
                .Host<AlphaModule>(h => h.Configure((_, module, hostServices) => seen.Add((module, hostServices)))));

            await using var provider = services.BuildServiceProvider();
            var module = provider.GetRequiredService<IModularModule>();
            await module.InitializeAsync();

            Assert.Equal(2, seen.Count);
            Assert.All(seen, call =>
            {
                Assert.Same(module, call.Module);
                // The root scope of the host's provider, which resolves the host's own singletons.
                Assert.Same(provider.GetRequiredService<PolochonOptions>(), call.HostServices.GetRequiredService<PolochonOptions>());
            });
        }

        /// <summary>Each builder knows the module it configures.</summary>
        [Fact]
        public void Builders_KnowTheirModuleType()
        {
            var types = new List<Type>();
            _ = new ServiceCollection().AddPolochon(p => p
                .Declare<AlphaModule>(m =>
                {
                    types.Add(m.ModuleType);
                    var durable = m.WithDurableInbox(_ => new DurableInbox());
                    types.Add(durable.ModuleType);
                    return durable;
                })
                .Host<AlphaModule>(h => types.Add(h.ModuleType)));

            Assert.Equal([typeof(AlphaModule), typeof(AlphaModule), typeof(AlphaModule)], types);
        }

        /// <summary>The configuration methods return the builder they were called on, for chaining.</summary>
        [Fact]
        public void Builders_ReturnThemselves()
        {
            _ = new ServiceCollection().AddPolochon(p =>
            {
                Assert.Same(p, p.WithoutEventBus());
                Assert.Same(p, p.Declare<AlphaModule>(m =>
                {
                    Assert.Same(m, m.Configure((_, _, _) => { }));
                    Assert.Same(m, m.ConfigureInfrastructure((_, _, _) => { }));
                    Assert.Same(m, m.ConfigureHostServices(_ => { }));
                    var durable = m.WithDurableInbox(_ => new DurableInbox());
                    Assert.Same(durable, durable.Configure((_, _, _) => { }));
                    Assert.Same(durable, durable.ConfigureInfrastructure((_, _, _) => { }));
                    Assert.Same(durable, durable.ConfigureHostServices(_ => { }));
                    return durable;
                }));
                Assert.Same(p, p.Host<AlphaModule>(h =>
                {
                    Assert.Same(h, h.Configure((_, _, _) => { }));
                    Assert.Same(h, h.ConfigureModule((_, _, _) => { }));
                    Assert.Same(h, h.ConfigureHostServices(_ => { }));
                }));
            });
        }

        /// <summary>
        /// <c>ConfigureHostServices</c> registers into the host's own collection, at once, from a
        /// declaration as from a host builder.
        /// </summary>
        [Fact]
        public void ConfigureHostServices_RegistersIntoTheHostCollection()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<AlphaModule>(m => m
                    .ConfigureHostServices(host => host.AddSingleton(new DeclarationMarker()))
                    .WithDurableInbox(_ => new DurableInbox()))
                .Host<BetaModule>(h => h.ConfigureHostServices(host => host.AddSingleton(new HostMarker()))));

            using var provider = services.BuildServiceProvider();

            Assert.NotNull(provider.GetService<DeclarationMarker>());
            Assert.NotNull(provider.GetService<HostMarker>());
        }

        /// <summary>Every module described is registered once, as an <see cref="IModularModule"/>.</summary>
        [Fact]
        public void AddPolochon_RegistersEveryModuleOnce()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<AlphaModule>(m => m.WithDurableInbox(_ => new DurableInbox()))
                .Host<AlphaModule>()
                .Host<BetaModule>());

            using var provider = services.BuildServiceProvider();
            var modules = provider.GetServices<IModularModule>().ToList();

            Assert.Equal(2, modules.Count);
            _ = Assert.Single(modules.OfType<AlphaModule>());
            _ = Assert.Single(modules.OfType<BetaModule>());
        }

        /// <summary>The event bus runs by default.</summary>
        [Fact]
        public void AddPolochon_RunsTheEventBusByDefault()
        {
            var services = new ServiceCollection().AddLogging();
            _ = services.AddPolochon();

            using var provider = services.BuildServiceProvider();

            Assert.True(provider.GetRequiredService<PolochonOptions>().EnableEventBus);
            Assert.NotNull(provider.GetService<EventBus>());
        }

        /// <summary><c>WithoutEventBus</c> leaves the event bus out of the host.</summary>
        [Fact]
        public void WithoutEventBus_DoesNotRegisterTheEventBus()
        {
            var services = new ServiceCollection().AddLogging();
            _ = services.AddPolochon(p => p.WithoutEventBus());

            using var provider = services.BuildServiceProvider();

            Assert.False(provider.GetRequiredService<PolochonOptions>().EnableEventBus);
            Assert.Null(provider.GetService<EventBus>());
            Assert.Null(provider.GetService<EventBusOptions>());
        }

        /// <summary>Polochon is added once per host, with every module in that single call.</summary>
        [Fact]
        public void AddPolochon_Twice_Throws()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p.Host<AlphaModule>());

            var exception = Assert.Throws<InvalidOperationException>(() => services.AddPolochon(p => p.Host<BetaModule>()));
            Assert.Contains("AddPolochon once", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A module is declared once.</summary>
        [Fact]
        public void Declare_Twice_Throws()
        {
            var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p => p
                .Declare<AlphaModule>(m => m.WithDurableInbox(_ => new DurableInbox()))
                .Declare<AlphaModule>(m => m.WithDurableInbox(_ => new DurableInbox()))));

            Assert.Contains("AlphaModule is already declared", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A module is hosted once.</summary>
        [Fact]
        public void Host_Twice_Throws()
        {
            var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p => p
                .Host<AlphaModule>()
                .Host<AlphaModule>()));

            Assert.Contains("AlphaModule is already hosted", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>Null callbacks are rejected when they are given.</summary>
        [Fact]
        public void NullCallbacks_Throw()
        {
            _ = Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddPolochon(p => p.Declare<AlphaModule>(null!)));
            _ = Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddPolochon(p => p.Declare<AlphaModule>(m => m.WithDurableInbox(null!))));
            _ = Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddPolochon(p => p.Host<AlphaModule>(h => h.ConfigureModule(null!))));
            _ = Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddPolochon());
        }

        private sealed class AlphaModule : ModuleBase
        {
            public AlphaModule()
                : base("Alpha", [])
            {
            }
        }

        private sealed class BetaModule : ModuleBase
        {
            public BetaModule()
                : base("Beta", [])
            {
            }
        }

        private sealed class DeclarationMarker;

        private sealed class HostMarker;

        /// <summary>Stands for a durable inbox: never read in these tests.</summary>
        private sealed class DurableInbox : IInbox
        {
            public ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
                => throw new NotSupportedException();

            public MessageValidation Validate(IIntegrationEvent message)
                => throw new NotSupportedException();

            public IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync(CancellationToken cancellationToken)
                => throw new NotSupportedException();

            public IAsyncEnumerable<IIntegrationEvent> ReadAllMessagesAsync(CancellationToken cancellationToken)
                => throw new NotSupportedException();
        }
    }
}
