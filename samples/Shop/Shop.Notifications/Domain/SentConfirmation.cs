using Polochon.Abstractions.Domain;

namespace Shop.Notifications.Domain
{
    /// <summary>A confirmation the Worker sent, identified by its order: recorded so a worker message delivered twice is sent once.</summary>
    internal sealed class SentConfirmation : Entity<Guid>
    {
        public SentConfirmation(Guid identifier, DateTimeOffset sentAt)
            : base(identifier)
        {
            SentAt = sentAt;
        }

        public DateTimeOffset SentAt { get; private set; }
    }
}
