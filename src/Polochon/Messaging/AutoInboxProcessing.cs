using Polochon.Abstractions.Modules;
using Polochon.Modules;

namespace Polochon.Messaging
{
    /// <summary>
    /// Registered in the host by <c>WithAutoInboxProcessing</c>: the inbox of
    /// <see cref="ModuleType"/> is processed automatically in this process, so drains leave it alone
    /// and the host does not report it as processed on request.
    /// </summary>
    /// <param name="ModuleType">The module whose inbox an <see cref="InboxProcessor"/> processes.</param>
    internal sealed record AutoInboxProcessing(Type ModuleType)
    {
        public static bool IsEnabledFor(IEnumerable<AutoInboxProcessing> registrations, Type moduleType)
            => registrations.Any(registration => registration.ModuleType == moduleType);

        /// <summary>The modules run here (facades left out) whose inbox is processed on request only.</summary>
        public static IEnumerable<ModuleBase> ProcessedOnRequest(IEnumerable<IModularModule> modules, IEnumerable<AutoInboxProcessing> registrations)
        {
            var automatic = registrations.ToList();
            return modules.OfType<ModuleBase>().Where(module => !module.IsFacade && !IsEnabledFor(automatic, module.GetType()));
        }
    }
}
