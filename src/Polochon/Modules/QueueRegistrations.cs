using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;

namespace Polochon.Modules
{
    /// <summary>
    /// A snapshot of how a module's container registers its queues, taken after its declaration's
    /// callbacks: a host's callbacks must leave a declared module's queues as its declaration made
    /// them, since every other process knows the module through that declaration alone.
    /// </summary>
    internal sealed class QueueRegistrations
    {
        // The outbox's error queue comes with the outbox (IOutboxMonitor.ErrorQueue): watching the
        // outbox covers it.
        private static readonly Type[] QueueTypes =
        [
            typeof(IInbox),
            typeof(IInboxWriter),
            typeof(IInboxReader),
            typeof(IPoisonQueue),
            typeof(IOutbox),
            typeof(IOutboxWriter),
            typeof(IOutboxReader),
        ];

        private readonly Dictionary<Type, ServiceDescriptor[]> registrations;

        private QueueRegistrations(Dictionary<Type, ServiceDescriptor[]> registrations)
        {
            this.registrations = registrations;
        }

        public static QueueRegistrations Capture(IServiceCollection services)
            => new(QueueTypes.ToDictionary(type => type, type => Registrations(services, type)));

        /// <summary>The queue types whose registrations differ in <paramref name="services"/>.</summary>
        public IEnumerable<Type> ChangedIn(IServiceCollection services)
            => QueueTypes.Where(type => !registrations[type].SequenceEqual(Registrations(services, type)));

        private static ServiceDescriptor[] Registrations(IServiceCollection services, Type type)
            => [.. services.Where(descriptor => descriptor.ServiceType == type)];
    }
}
