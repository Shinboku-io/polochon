namespace Polochon.Modules
{
    /// <summary>
    /// A check run once a module's container is built (<see cref="ModuleBase.InitializeAsync"/>),
    /// so a configuration mistake fails the host's startup instead of the first message. Register
    /// implementations in the module's container (e.g. from a <c>With…()</c> extension); they run in
    /// registration order.
    /// </summary>
    public interface IModuleStartupCheck
    {
        /// <summary>Throws if the module is not configured as this check requires.</summary>
        /// <param name="moduleServices">The module's built service provider.</param>
        /// <exception cref="InvalidOperationException">The module is misconfigured; the message says how to fix it.</exception>
        void Check(IServiceProvider moduleServices);
    }
}
