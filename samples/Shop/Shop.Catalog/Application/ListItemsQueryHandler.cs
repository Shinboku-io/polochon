using Microsoft.EntityFrameworkCore;
using Polochon.Abstractions.CQRS;
using Shop.Catalog.Infrastructure;
using Shop.Contracts.Catalog;

namespace Shop.Catalog.Application
{
    /// <summary>Lists the catalog's items, read without tracking.</summary>
    internal sealed class ListItemsQueryHandler : IQueryHandler<ListItemsQuery, IReadOnlyList<ItemView>>
    {
        private readonly CatalogDbContext context;

        public ListItemsQueryHandler(CatalogDbContext context)
        {
            this.context = context;
        }

        public async ValueTask<IReadOnlyList<ItemView>> HandleAsync(ListItemsQuery query, CancellationToken cancellationToken)
            => await context.Items
                .AsNoTracking()
                .OrderBy(item => item.Name)
                .Select(item => new ItemView(item.Identifier, item.Name))
                .ToListAsync(cancellationToken);
    }
}
