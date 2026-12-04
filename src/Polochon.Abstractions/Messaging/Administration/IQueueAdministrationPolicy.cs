using Polochon.Abstractions.CQRS;

namespace Polochon.Abstractions.Messaging.Administration
{
    /// <summary>
    /// Decides whether a queue administration request (see <see cref="IQueueAdministrationRequest"/>)
    /// may run in a module: implemented by the application, typically to check the caller's roles,
    /// and registered with <c>WithQueueAdministration&lt;TModule, TPolicy&gt;()</c>. Without one, the
    /// module rejects every such request (<see cref="QueueAdministrationCodes.NotEnabled"/>).
    /// </summary>
    /// <remarks>
    /// Resolved from the module's container, in the request's DI scope: it can depend on the
    /// module's scoped services, such as <c>IUserIdentityProvider</c>. It runs after the request's
    /// own checks (e.g. a missing message id) and before its handler. A command it rejects reports
    /// a failed <c>CommandResult</c> carrying its errors; a query it rejects throws
    /// <see cref="MessageValidationException"/>.
    /// </remarks>
    /// <example>
    /// <code>
    /// internal sealed class InventoryAdministrationPolicy(IUserIdentityProvider user) : IQueueAdministrationPolicy
    /// {
    ///     public ValueTask&lt;IReadOnlyList&lt;ValidationError&gt;&gt; ValidateAsync(IQueueAdministrationRequest request, CancellationToken cancellationToken)
    ///         => ValueTask.FromResult&lt;IReadOnlyList&lt;ValidationError&gt;&gt;(
    ///             request is IQuery&lt;object&gt; || user.IsInRole("operator")
    ///                 ? []
    ///                 : [new ValidationError { Code = QueueAdministrationCodes.Forbidden, Message = "Operators only." }]);
    /// }
    /// </code>
    /// </example>
    public interface IQueueAdministrationPolicy
    {
        /// <summary>Checks whether <paramref name="request"/> may run.</summary>
        /// <param name="request">The request, e.g. a <see cref="PurgeErrorQueueCommand"/>.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Why the request may not run; empty when it may.</returns>
        ValueTask<IReadOnlyList<ValidationError>> ValidateAsync(IQueueAdministrationRequest request, CancellationToken cancellationToken);
    }
}
