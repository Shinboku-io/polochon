using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
        [Fact(DisplayName = "A module hosted without being declared runs as a local module")]
        public async Task HostWithoutDeclareRunsALocalModule()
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
        [Theory(DisplayName = "A declared and hosted module runs its declaration's callbacks, then its host's")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DeclareAndHostRunsTheDeclarationThenTheHost(bool hostFirst)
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
                    .WithTestDurableInbox(_ => new DurableInbox())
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
        [Fact(DisplayName = "A module declared without being hosted is a facade running only its declaration")]
        public async Task DeclareWithoutHostMakesAFacade()
        {
            var calls = new List<string>();
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<AlphaModule>(m => m
                    .WithTestDurableInbox(_ => new DurableInbox())
                    .ConfigureInfrastructure((_, _, _) => calls.Add("declaration"))));

            await using var provider = services.BuildServiceProvider();
            var module = Assert.IsType<AlphaModule>(provider.GetRequiredService<IModularModule>());
            await module.InitializeAsync();

            Assert.True(module.IsFacade);
            Assert.Equal(["declaration"], calls);
            _ = Assert.IsType<DurableInbox>(module.GetRequiredService<IInbox>());
        }

        /// <summary>Every builder callback gets the module and the host's root provider.</summary>
        [Fact(DisplayName = "Builder callbacks get the module and the host's provider")]
        public async Task CallbacksGetTheModuleAndTheHostProvider()
        {
            var seen = new List<(IModularModule Module, IServiceProvider HostServices)>();
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<AlphaModule>(m => m
                    .WithTestDurableInbox(_ => new DurableInbox())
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
        [Fact(DisplayName = "Every builder knows its module type")]
        public void BuildersKnowTheirModuleType()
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
        [Fact(DisplayName = "Every builder method returns its builder")]
        public void BuildersReturnThemselves()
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
        [Fact(DisplayName = "ConfigureHostServices registers into the host's collection")]
        public void ConfigureHostServicesRegistersIntoTheHostCollection()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<AlphaModule>(m => m
                    .ConfigureHostServices(host => host.AddSingleton(new DeclarationMarker()))
                    .WithTestDurableInbox(_ => new DurableInbox()))
                .Host<AlphaModule>(h => h.ConfigureHostServices(host => host.AddSingleton(new HostMarker()))));

            using var provider = services.BuildServiceProvider();

            Assert.NotNull(provider.GetService<DeclarationMarker>());
            Assert.NotNull(provider.GetService<HostMarker>());
        }

        /// <summary>Every module described is registered once, as an <see cref="IModularModule"/>.</summary>
        [Fact(DisplayName = "Every module is registered once")]
        public void AddPolochonRegistersEveryModuleOnce()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Declare<AlphaModule>(m => m.WithTestDurableInbox(_ => new DurableInbox()))
                .Host<AlphaModule>()
                .Host<BetaModule>());

            using var provider = services.BuildServiceProvider();
            var modules = provider.GetServices<IModularModule>().ToList();

            Assert.Equal(2, modules.Count);
            _ = Assert.Single(modules.OfType<AlphaModule>());
            _ = Assert.Single(modules.OfType<BetaModule>());
        }

        /// <summary>The event bus runs by default.</summary>
        [Fact(DisplayName = "The event bus runs by default")]
        public void AddPolochonRunsTheEventBusByDefault()
        {
            var services = new ServiceCollection().AddLogging();
            _ = services.AddPolochon();

            using var provider = services.BuildServiceProvider();

            Assert.True(provider.GetRequiredService<PolochonOptions>().EnableEventBus);
            Assert.NotNull(provider.GetService<EventBus>());
        }

        /// <summary><c>WithoutEventBus</c> leaves the event bus out of the host.</summary>
        [Fact(DisplayName = "WithoutEventBus leaves the event bus out")]
        public void WithoutEventBusDoesNotRegisterTheEventBus()
        {
            var services = new ServiceCollection().AddLogging();
            _ = services.AddPolochon(p => p.WithoutEventBus());

            using var provider = services.BuildServiceProvider();

            Assert.False(provider.GetRequiredService<PolochonOptions>().EnableEventBus);
            Assert.Null(provider.GetService<EventBus>());
            Assert.Null(provider.GetService<EventBusOptions>());
        }

        /// <summary>
        /// The host starts hosted services in registration order: the lifecycle service, which
        /// initializes the modules, must come before the hosted services a module's builder adds
        /// (an inbox processor reads its module's inbox as it starts) and before the event bus. Every
        /// module processed automatically gets its own processor.
        /// </summary>
        [Fact(DisplayName = "The lifecycle service starts before every module's inbox processor and the event bus")]
        public async Task LifecycleServiceStartsFirst()
        {
            var services = new ServiceCollection().AddLogging();
            _ = services.AddPolochon(p => p
                .Host<AlphaModule>(h => h.WithAutoInboxProcessing())
                .Host<BetaModule>(h => h.WithAutoInboxProcessing()));
            await using var provider = services.BuildServiceProvider();
            var hosted = provider.GetServices<IHostedService>().ToList();

            Assert.Collection(
                hosted,
                first => Assert.IsType<LifecycleService>(first),
                second => Assert.IsType<InboxProcessor>(second),
                third => Assert.IsType<InboxProcessor>(third),
                fourth => Assert.IsType<EventBus>(fourth));

            foreach (var service in hosted)
            {
                await service.StartAsync(CancellationToken.None);
            }

            foreach (var service in Enumerable.Reverse(hosted))
            {
                await service.StopAsync(CancellationToken.None);
            }
        }

        /// <summary>Polochon is added once per host, with every module in that single call.</summary>
        [Fact(DisplayName = "AddPolochon called twice throws")]
        public void AddPolochonTwiceThrows()
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p.Host<AlphaModule>());

            var exception = Assert.Throws<InvalidOperationException>(() => services.AddPolochon(p => p.Host<BetaModule>()));
            Assert.Contains("AddPolochon once", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A module is declared once.</summary>
        [Fact(DisplayName = "A module declared twice throws")]
        public void DeclareTwiceThrows()
        {
            var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p => p
                .Declare<AlphaModule>(m => m.WithDurableInbox(_ => new DurableInbox()))
                .Declare<AlphaModule>(m => m.WithDurableInbox(_ => new DurableInbox()))));

            Assert.Contains("AlphaModule is already declared", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>A module is hosted once.</summary>
        [Fact(DisplayName = "A module hosted twice throws")]
        public void HostTwiceThrows()
        {
            var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPolochon(p => p
                .Host<AlphaModule>()
                .Host<AlphaModule>()));

            Assert.Contains("AlphaModule is already hosted", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>Null callbacks are rejected when they are given.</summary>
        [Fact(DisplayName = "Null callbacks throw")]
        public void NullCallbacksThrow()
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
