namespace Polochon
{
    /// <summary>
    /// How this process runs Polochon, as set by <c>AddPolochon(p => ...)</c>. Registered in the
    /// host's container.
    /// </summary>
    public sealed class PolochonOptions
    {
        /// <summary>
        /// Whether this process runs the event bus, which relays every module's outbox to the inboxes
        /// of the modules handling its events. <c>true</c> unless <see cref="PolochonBuilder.WithoutEventBus"/>
        /// is called; another process must then relay the outboxes of the modules hosted here.
        /// </summary>
        public bool EnableEventBus { get; internal set; } = true;
    }
}
