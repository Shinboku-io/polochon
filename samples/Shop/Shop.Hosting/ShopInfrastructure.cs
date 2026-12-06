namespace Shop.Hosting
{
    /// <summary>Where the distributed shop keeps its durable queues and databases: the <c>Shop</c> configuration section.</summary>
    public sealed class ShopInfrastructure
    {
        /// <summary>Gets or sets the Azure Storage connection string of the modules' Azure Storage queues.</summary>
        public required string QueueEndpoint { get; set; }

        /// <summary>Gets or sets the catalog's SQL Server connection string.</summary>
        public required string CatalogDatabase { get; set; }

        /// <summary>Gets or sets the orders module's SQL Server connection string.</summary>
        public required string OrdersDatabase { get; set; }

        /// <summary>Gets or sets the notifications module's SQL Server connection string.</summary>
        public required string NotificationsDatabase { get; set; }
    }
}
