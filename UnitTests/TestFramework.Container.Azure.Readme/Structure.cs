using Microsoft.EntityFrameworkCore;
using TestFramework.Azure.Identifier;

namespace TestFramework.Container.Azure.Readme.Structure;

#region snippet:declared-structure
public sealed class Storage : DockerStorageAccountDefinition
{
    public override StorageAccountIdentifier Identifier => "storage";

    protected override string? BlobContainerName => "inbox";

    protected override void ConfigureStorage(DockerStorageAccountBuilder storage)
        => storage.BlobContainer("maps").BlobContainer("archive").Table("audit");
}

public sealed class Rules : DockerCosmosDbDefinition
{
    public override CosmosDbIdentifier Identifier => "rules";
    protected override string? DatabaseName => "rules";
    protected override string? ContainerName => "rules";
    protected override string? PartitionKeyPath => "/tenantId";
}

public sealed class Orders : DockerSqlDatabaseDefinition<OrdersContext>
{
    public override SqlDatabaseIdentifier Identifier => "orders";
    protected override string? DatabaseName => "orders";
    protected override OrdersContext CreateContext(DbContextOptions<OrdersContext> options) => new(options);
}
#endregion

public sealed class OrdersContext(DbContextOptions<OrdersContext> options) : DbContext(options);
