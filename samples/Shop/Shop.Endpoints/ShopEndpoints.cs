using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Results;
using Shop.Contracts.Catalog;
using Shop.Contracts.Orders;

namespace Shop.Endpoints
{
    /// <summary>
    /// Maps the shop's endpoints. Each one only sends a command or query through the host's
    /// <see cref="IPolochonDispatcher"/>, which routes it to the module handling it, wherever it is
    /// written.
    /// </summary>
    public static class ShopEndpoints
    {
        /// <summary>Maps the catalog's endpoints: <c>GET</c> and <c>POST /catalog/items</c>.</summary>
        /// <param name="endpoints">The host's endpoints.</param>
        /// <returns>The same endpoints, for chaining.</returns>
        public static IEndpointRouteBuilder MapCatalogEndpoints(this IEndpointRouteBuilder endpoints)
        {
            _ = endpoints.MapGet("/catalog/items", async (IPolochonDispatcher dispatcher, CancellationToken cancellationToken)
                => Results.Ok(await dispatcher.SendQueryAsync(new ListItemsQuery(), cancellationToken)));

            _ = endpoints.MapPost("/catalog/items", async (RegisterItemRequest request, IPolochonDispatcher dispatcher, CancellationToken cancellationToken) =>
            {
                var itemId = Guid.NewGuid();
                var result = await dispatcher.SendCommandAsync(new RegisterItemCommand { ItemId = itemId, Name = request.Name }, cancellationToken);
                return result.IsSuccess ? Results.Created($"/catalog/items/{itemId}", new ItemView(itemId, request.Name)) : Problem(result);
            });

            return endpoints;
        }

        /// <summary>Maps the orders module's endpoints: <c>GET /orders/items</c> and <c>POST /orders</c>.</summary>
        /// <param name="endpoints">The host's endpoints.</param>
        /// <returns>The same endpoints, for chaining.</returns>
        public static IEndpointRouteBuilder MapOrdersEndpoints(this IEndpointRouteBuilder endpoints)
        {
            _ = endpoints.MapGet("/orders/items", async (IPolochonDispatcher dispatcher, CancellationToken cancellationToken)
                => Results.Ok(await dispatcher.SendQueryAsync(new ListOrderableItemsQuery(), cancellationToken)));

            _ = endpoints.MapPost("/orders", async (PlaceOrderRequest request, IPolochonDispatcher dispatcher, CancellationToken cancellationToken) =>
            {
                var orderId = Guid.NewGuid();
                var command = new PlaceOrderCommand { OrderId = orderId, ItemId = request.ItemId, Quantity = request.Quantity };
                var result = await dispatcher.SendCommandAsync(command, cancellationToken);
                return result.IsSuccess ? Results.Created($"/orders/{orderId}", command) : Problem(result);
            });

            return endpoints;
        }

        private static IResult Problem(CommandResult result)
            => Results.Problem(
                title: result.Result.Status,
                statusCode: StatusCodes.Status422UnprocessableEntity,
                extensions: new Dictionary<string, object?> { ["code"] = result.Result.Code });
    }
}
