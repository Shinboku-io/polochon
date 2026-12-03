using Microsoft.Extensions.DependencyInjection;
using Polochon.Modules;
using Xunit;

namespace Polochon.Tests.Modules
{
    /// <summary>
    /// Tests for <see cref="IModuleStartupCheck"/>: checks registered in a module's container run
    /// once it is built, and a failing one fails <see cref="ModuleBase.InitializeAsync"/>, naming the module.
    /// </summary>
    public sealed class ModuleStartupCheckTests
    {
        /// <summary>Every registered check runs, in order, with the module's services.</summary>
        [Fact(DisplayName = "Startup checks run when the module initializes")]
        public async Task StartupChecksRun()
        {
            var calls = new List<string>();
            await using var module = new CheckedModule(new RecordingCheck("first", calls), new RecordingCheck("second", calls));

            await module.InitializeAsync();

            Assert.Equal(["first", "second"], calls);
        }

        /// <summary>A failing check fails the initialization, naming the module and keeping the cause.</summary>
        [Fact(DisplayName = "A failing startup check fails the initialization and names the module")]
        public async Task FailingStartupCheckFailsInitialization()
        {
            await using var module = new CheckedModule(new FailingCheck());

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => module.InitializeAsync());

            Assert.Contains("'checked'", exception.Message, StringComparison.Ordinal);
            Assert.Contains(FailingCheck.Reason, exception.Message, StringComparison.Ordinal);
            Assert.IsType<InvalidOperationException>(exception.InnerException);
        }

        private sealed class RecordingCheck(string name, List<string> calls) : IModuleStartupCheck
        {
            public void Check(IServiceProvider moduleServices)
            {
                Assert.NotNull(moduleServices.GetService<IServiceScopeFactory>());
                calls.Add(name);
            }
        }

        private sealed class FailingCheck : IModuleStartupCheck
        {
            public const string Reason = "the outbox table is not mapped";

            public void Check(IServiceProvider moduleServices) => throw new InvalidOperationException(Reason);
        }

        private sealed class CheckedModule : ModuleBase
        {
            private readonly IModuleStartupCheck[] checks;

            public CheckedModule(params IModuleStartupCheck[] checks)
                : base("checked", [])
            {
                this.checks = checks;
            }

            protected override void ConfigureAdditionalServices(IServiceCollection services)
            {
                foreach (var check in checks)
                {
                    services.AddSingleton(check);
                }
            }
        }
    }
}
