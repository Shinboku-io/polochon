using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// An <see cref="OutboxMessage"/> leased from a <see cref="SqlServerOutbox{TContext}"/>: carries
    /// the row and the lease needed to settle it.
    /// </summary>
    internal sealed class SqlServerOutboxMessage : OutboxMessage
    {
        public SqlServerOutboxMessage(object owner, long sequence, Guid leaseId, Guid messageId, IIntegrationEvent message, int attempt, IReadOnlyCollection<string>? destinations)
            : base(messageId, message, attempt, destinations)
        {
            Owner = owner;
            Sequence = sequence;
            LeaseId = leaseId;
        }

        /// <summary>The outbox that leased this message; only it can settle it.</summary>
        public object Owner { get; }

        /// <summary>The row's <see cref="OutboxRecord.Sequence"/>.</summary>
        public long Sequence { get; }

        /// <summary>The lease held on the row; settling only applies while it is still held.</summary>
        public Guid LeaseId { get; }

        /// <summary>Whether the message was handed out to the reader (as opposed to only leased).</summary>
        public bool Yielded { get; set; }

        /// <summary>Whether the message was completed or abandoned, releasing its lease.</summary>
        public bool Settled { get; set; }
    }
}
