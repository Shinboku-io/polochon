using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Polochon.Abstractions.Modules;

namespace Polochon.Modules
{
    /// <summary>
    /// Provides extension methods for configuring hosted Polochon modules.
    /// </summary>
    public static class ServiceRegister
    {
        /// <summary>
        /// Hands a module its own settings object, provided by the host at registration time (e.g. bound
        /// from a configuration section), by registering it into the module's isolated container - where the
        /// host's own <c>IOptions&lt;T&gt;</c> registrations never reach. Handlers and services inside the
        /// module can then inject either <see cref="IOptions{TOptions}"/> or <typeparamref name="TOptions"/>
        /// itself, e.g. <c>p.Host&lt;TModule&gt;(h => h.WithOptions(new MyModuleOptions { ... }))</c>.
        /// </summary>
        /// <typeparam name="TOptions">The module's settings type.</typeparam>
        /// <param name="builder">The hosted module's builder.</param>
        /// <param name="options">The settings instance, shared as a singleton within the module.</param>
        /// <returns>The same builder, for chaining.</returns>
        public static IHostedModuleBuilder WithOptions<TOptions>(this IHostedModuleBuilder builder, TOptions options)
            where TOptions : class
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(options);

            return builder.ConfigureModule((services, _, _) =>
            {
                _ = services.AddSingleton(options);
                _ = services.AddSingleton(Options.Create(options));
            });
        }
    }
}
