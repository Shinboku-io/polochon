using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Durable <see cref="IInbox"/> stored in a table of the module's own <typeparamref name="TContext"/>
    /// (see <see cref="ModelBuilderExtensions.AddPolochonInbox"/>), paired with its
    /// <see cref="SqlServerPoisonQueue{TContext}"/> in a table of the same database. A message leaves the
    /// inbox only once its outcome is written: deleted once handled, or moved to the poison table - in
    /// the same statement - when it is invalid. A valid message whose handling fails is never deleted nor
    /// dead-lettered: it waits <see cref="SqlServerInboxOptions.RetryDelay"/> and is received again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Receiving.</b> Rows readable now are leased in batches of
    /// <see cref="SqlServerInboxOptions.ClaimBatchSize"/>, in insertion order: readers in any process skip
    /// them until the lease expires (<see cref="SqlServerInboxOptions.LeaseDuration"/>). The batch's
    /// lease is renewed every half of it until each of its messages is settled or given back, so a long
    /// handling does not let another reader receive the message too. A lease only runs out when its
    /// reader stops, and the row is then received again: delivery is at least once. Every date comes
    /// from the database clock.
    /// </para>
    /// <para>
    /// <b>Retried.</b> A message given back with <see cref="InboxMessage.RetryLaterAsync"/> keeps its
    /// position, with its error, and is readable again after the retry delay; a pass never receives it
    /// twice. One left unsettled when the next message is requested, or when the enumeration ends, is
    /// readable again at once.
    /// </para>
    /// <para>
    /// <b>Unknown and unreadable rows.</b> A row whose type this process does not know (e.g. delivered by
    /// a newer version of another module during a rolling deployment) stays in the inbox, with a
    /// warning, and is received again after <see cref="SqlServerInboxOptions.UnknownTypeRetryDelay"/>.
    /// Only a row that cannot be read (invalid JSON, a type that is not an <see cref="IQueuedMessage"/>) is moved
    /// to the poison table as unreadable.
    /// </para>
    /// <para>
    /// Its monitor supports every capability (<see cref="QueueMonitorCapabilities.All"/>), except that a
    /// message being handled - a reader holds its lease - cannot be abandoned.
    /// </para>
    /// </remarks>
    /// <typeparam name="TContext">The module's EF Core context, which maps the inbox and poison tables.</typeparam>
    public sealed class SqlServerInbox<TContext> : IInbox, IInboxMonitor
        where TContext : DbContext
    {
        private readonly SqlServerInboxCore<TContext, InboxRecord, PoisonRecord> core;

        /// <summary>
        /// Initializes a new instance of the <see cref="SqlServerInbox{TContext}"/> class.
        /// </summary>
        /// <param name="scopeFactory">Creates the DI scope each database operation resolves its <see cref="IDbContextFactory{TContext}"/> from.</param>
        /// <param name="options">Leases, delays and batch size.</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline.</param>
        /// <param name="timeProvider">Paces the renewal of received messages' leases; leases themselves use the database clock. Defaults to <see cref="TimeProvider.System"/>.</param>
        /// <exception cref="ArgumentNullException">A required argument is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="SqlServerInboxOptions"/>.</exception>
        public SqlServerInbox(
            IServiceScopeFactory scopeFactory,
            SqlServerInboxOptions options,
            ILogger<SqlServerInbox<TContext>> logger,
            TimeProvider? timeProvider = null)
        {
            ArgumentNullException.ThrowIfNull(scopeFactory);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(logger);
            options.Validate();

            core = new(scopeFactory, options, logger, timeProvider ?? TimeProvider.System, nameof(ModelBuilderExtensions.AddPolochonInbox));
        }

        /// <inheritdoc/>
        public QueueMonitorCapabilities Capabilities => core.Capabilities;

        /// <inheritdoc/>
        /// <remarks>
        /// Valid when the message's type name fits the table and resolves back to its type, and its JSON
        /// is the same after being read back and serialized again (see <see cref="JsonRoundTrip"/>).
        /// </remarks>
        public MessageValidation Validate(IQueuedMessage message) => core.Validate(message);

        /// <inheritdoc/>
        /// <remarks>Stores the message in a transaction of its own, once <see cref="Validate"/> accepts it.</remarks>
        /// <exception cref="InvalidIntegrationEventException">The inbox cannot store <paramref name="message"/>, an integration event.</exception>
        /// <exception cref="ArgumentException">The inbox cannot store <paramref name="message"/>, a message of another kind.</exception>
        public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken)
            => core.PublishMessageAsync(message, cancellationToken);

        /// <inheritdoc/>
        /// <exception cref="Exception">The inbox table could not be read, or an unreadable row could not be moved to the poison table.</exception>
        public IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync(CancellationToken cancellationToken)
            => core.ReceiveMessagesAsync(cancellationToken);

        /// <inheritdoc/>
        /// <remarks>
        /// Built on <see cref="ReceiveMessagesAsync"/>: a message is deleted once the next one is
        /// requested (or the enumeration reaches the end), and kept if the caller's loop stops before -
        /// e.g. its body throws - readable again at once.
        /// </remarks>
        /// <exception cref="Exception">The inbox table could not be read, or an unreadable row could not be moved to the poison table.</exception>
        public IAsyncEnumerable<IQueuedMessage> ReadAllMessagesAsync(CancellationToken cancellationToken)
            => core.ReadAllMessagesAsync(cancellationToken);

        /// <inheritdoc/>
        public ValueTask<long> CountAsync(CancellationToken cancellationToken) => core.CountAsync(cancellationToken);

        /// <inheritdoc/>
        /// <remarks>One query, covered by the claim index; dates come from the database clock.</remarks>
        public ValueTask<QueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken) => core.GetStatisticsAsync(cancellationToken);

        /// <inheritdoc/>
        public ValueTask<MessagePage> PeekAsync(string? cursor, int pageSize, CancellationToken cancellationToken)
            => core.PeekAsync(cursor, pageSize, cancellationToken);

        /// <inheritdoc/>
        /// <remarks>
        /// In one statement, the row is deleted from the inbox and written to the poison table as it is
        /// stored, with the reason - unless a reader holds a live lease on it (it is being handled): it
        /// then stays, and this returns <c>false</c>. A message waiting for a retry can be abandoned.
        /// </remarks>
        public ValueTask<bool> AbandonAsync(string messageId, string reason, CancellationToken cancellationToken)
            => core.AbandonAsync(messageId, reason, cancellationToken);
    }
}
