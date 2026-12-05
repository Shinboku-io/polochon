namespace Shop.Hosting
{
    /// <summary>Where the distributed shop keeps its durable queues and databases: the <c>Shop</c> configuration section.</summary>
    public sealed class ShopInfrastructure
    {
        /// <summary>Gets or sets the Azure Storage connection string of the modules' inbox queues.</summary>
        public required string QueueEndpoint { get; set; }

        /// <summary>Gets or sets the catalog's SQL Server connection string.</summary>
        public required string CatalogDatabase { get; set; }

        /// <summary>Gets or sets the orders module's SQL Server connection string.</summary>
        public required string OrdersDatabase { get; set; }
    }
}
