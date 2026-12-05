using Microsoft.EntityFrameworkCore;
using Polochon.Abstractions.CQRS;
using Shop.Contracts.Catalog;
using Shop.Contracts.Orders;
using Shop.Orders.Infrastructure;

namespace Shop.Orders.Application
{
    /// <summary>Lists the items this module can take orders for, read without tracking.</summary>
    internal sealed class ListOrderableItemsQueryHandler : IQueryHandler<ListOrderableItemsQuery, IReadOnlyList<ItemView>>
    {
        private readonly OrdersDbContext context;

        public ListOrderableItemsQueryHandler(OrdersDbContext context)
        {
            this.context = context;
        }

        public async ValueTask<IReadOnlyList<ItemView>> HandleAsync(ListOrderableItemsQuery query, CancellationToken cancellationToken)
            => await context.OrderableItems
                .AsNoTracking()
                .OrderBy(item => item.Name)
                .Select(item => new ItemView(item.Identifier, item.Name))
                .ToListAsync(cancellationToken);
    }
}
