using Polochon.Abstractions.CQRS;

namespace Shop.Orders.Application
{
    /// <summary>Records an item the catalog registered: internal, sent only by <see cref="ItemRegisteredHandler"/>.</summary>
    /// <param name="ItemId">The item's identifier.</param>
    /// <param name="Name">The item's name.</param>
    internal sealed record RecordOrderableItemCommand(Guid ItemId, string Name) : ICommand;
}
