using Polochon.Abstractions.Results;

namespace Shop.Notifications.Application
{
    /// <summary>The notifications module's failure codes: internal, since no other module sends it anything.</summary>
    internal static class NotificationsErrors
    {
        /// <summary>A confirmation request that can never be sent: no item name, or a quantity that is not positive.</summary>
        public static readonly ResultCode InvalidConfirmation = new() { Code = -3001, Status = "INVALID_CONFIRMATION" };
    }
}
