using Polochon.Abstractions.Domain;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Destination for an invalid message - the "dead letter" counterpart to <see cref="IInbox"/>.
    /// Every module gets a default, in-memory implementation out of the box (see
    /// <c>MemoryErrorQueue</c>), so an invalid message is recorded instead of silently dropped,
    /// even without opting into a persistent inbox like an Azure Storage Queue-backed one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only invalid messages belong here: one that cannot be read back, or whose handling says it
    /// is invalid (see <see cref="PoisonMessageException.IsPoison"/>). A valid message that failed
    /// is retried from where it is, never dead-lettered.
    /// </para>
    /// <para>
    /// A message is removed from its source only once it is written here: an implementation must
    /// throw when it could not write the message, never swallow the failure, so the message stays
    /// at its source.
    /// </para>
    /// <para>
    /// Write-only: the kernel never reads failures back by itself. Operators read, delete, requeue
    /// or purge them through the queue's <see cref="IErrorQueueMonitor"/>.
    /// </para>
    /// </remarks>
    public interface IErrorQueue
    {
        /// <summary>
        /// Records that <paramref name="message"/> is invalid, with <paramref name="exception"/>
        /// as the reason.
        /// </summary>
        /// <param name="message">The invalid integration event.</param>
        /// <param name="exception">Why the message is invalid.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is recorded.</returns>
        /// <exception cref="Exception">The message could not be recorded.</exception>
        ValueTask PublishFailedMessageAsync(IIntegrationEvent message, Exception exception, CancellationToken cancellationToken);

        /// <summary>
        /// Records a message that could not be read back as an integration event, with its original
        /// content and <paramref name="exception"/> as the reason.
        /// </summary>
        /// <param name="message">The unreadable message, as it was found.</param>
        /// <param name="exception">Why the message could not be read.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is recorded.</returns>
        /// <exception cref="Exception">The message could not be recorded.</exception>
        ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken);
    }
}
