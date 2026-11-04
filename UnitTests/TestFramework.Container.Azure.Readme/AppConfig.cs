using TestFramework.Azure.Configuration;
using TestFramework.Azure.Identifier;
using TestFramework.Container.Sources;
using TestFramework.Core.Environment.Graph;

namespace TestFramework.Container.Azure.Readme.AppConfig;

#region snippet:app-config-map
// Written once for the solution: which keys of the app's settings carry which resource.
public sealed class OrdersAppMap : AppConfigMap
{
    protected override void Map(AppConfigMapBuilder map) => map
        .ServiceBusConnection("ServiceBus:ConnectionString", _ => "orders-out")
        .ServiceBusEntityPath("ServiceBus:Entities:{entity}:EntityPath", match => match["entity"] switch
        {
            "Errors" => AzureServiceBusEntity.Queue("orders-errors"),
            "BillingIn" => AzureServiceBusEntity.Topic("billing-in"),
            _ => AzureServiceBusEntity.Topic("orders-out"),
        })
        .ServiceBusSubscriptionName("ServiceBus:Entities:{entity}:Subscription", _ => "billing-in")
        .BlobConnection("Storage:ConnectionString", _ => "orders-storage")
        .BlobContainerName("Storage:InvoiceContainer", _ => ("orders-storage", "invoices"))
        .Unreachable("Pricing:BaseUrl")
        .Keep("Features:FastCheckout", "FUNCTIONS_WORKER_RUNTIME");
}
#endregion

#region snippet:app-config-entities
// One identifier per entity, declared in one place with the topology that creates them.
public sealed class OrdersBusEntities : DockerServiceBusEntitiesDefinition
{
    protected override void ConfigureEntities(DockerServiceBusEntitiesBuilder entities) => entities
        .Topic("orders-out", "orders-out")
        .Subscription("billing-in", "orders-out", "billing")
        .Queue("orders-errors", "orders-errors");

    protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder) => builder
        .AddNamespace("sbemulatorns", ns => ns
            .AddTopic("orders-out", topic => topic.AddSubscription("billing"))
            .AddQueue("orders-errors"));
}
#endregion

public sealed class OrdersStorage : DockerStorageAccountDefinition
{
    public override StorageAccountIdentifier Identifier => "orders-storage";

    protected override string? BlobContainerName => "invoices";
}

#region snippet:app-config-use
public sealed class OrdersFunctionApp : DockerFunctionAppDefinition
{
    public override FunctionAppIdentifier Identifier => "orders";

    public override ContainerSource Source => ContainerSource.Project("../Orders/Orders.csproj").BuiltOnHost();

    // The app's own settings file, read where the app keeps it; every key reaches the container from the environment.
    protected override void Configure(DockerFunctionAppBuilder builder)
        => builder.UseAppConfig<OrdersAppMap>(AppSettings.FromFile("../Orders/local.settings.json"));
}
#endregion
