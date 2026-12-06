namespace Polochon.Modules
{
    /// <summary>
    /// Registered in the host for every module it knows: how this process runs it, so drains, the
    /// startup log and the Worker run know which module to process.
    /// </summary>
    /// <param name="ModuleType">The module.</param>
    /// <param name="Mode">How this process runs it: <c>null</c> for a facade.</param>
    /// <param name="IsProcessedContinuously">For a Host, whether its inbox pump is on; for a Worker, whether it processes its worker inbox continuously.</param>
    internal sealed record ModuleRun(Type ModuleType, ModuleMode? Mode, bool IsProcessedContinuously)
    {
        /// <summary>A Host whose inbox pump is off: its inbox is drained on request.</summary>
        public bool IsDrainedHost => Mode == ModuleMode.Host && !IsProcessedContinuously;

        /// <summary>A Worker that drains its worker inbox on request.</summary>
        public bool IsDrainedWorker => Mode == ModuleMode.Worker && !IsProcessedContinuously;

        /// <summary>How this process runs the module, for the startup log.</summary>
        public string Describe() => (Mode, IsProcessedContinuously) switch
        {
            (ModuleMode.Host, true) => "Host (inbox pump on)",
            (ModuleMode.Host, false) => "Host (inbox pump off, drained on request)",
            (ModuleMode.Worker, true) => "Worker (worker inbox processed continuously)",
            (ModuleMode.Worker, false) => "Worker (worker inbox drained on request)",
            _ => "facade",
        };
    }
}
