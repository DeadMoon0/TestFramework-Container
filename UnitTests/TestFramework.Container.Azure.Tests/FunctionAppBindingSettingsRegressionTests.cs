using System;
using System.Collections.Generic;
using System.Linq;
using TestFramework.Azure;
using TestFramework.Azure.Identifier;
using TestFramework.Container.Sources;
using TestFramework.Core.Environment.Graph;
using Xunit;

namespace TestFramework.Container.Azure.Tests;

/// <summary>
/// Pins the settings a Function App's <c>Use{Kind}</c> bindings hand the host, as they were before the emulators
/// published their in-network addresses themselves.
/// </summary>
/// <remarks>
/// The run below holds what the emulators publish once they start: the address the test process reaches, and the
/// one a container on the network reaches. Every setting is compared, so a change in what an app is handed shows
/// up as a diff here rather than as an app that cannot connect.
/// </remarks>
public class FunctionAppBindingSettingsRegressionTests
{
    private const string StorageHost = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=a2V5;BlobEndpoint=http://127.0.0.1:51000/devstoreaccount1;QueueEndpoint=http://127.0.0.1:51001/devstoreaccount1;TableEndpoint=http://127.0.0.1:51002/devstoreaccount1;";
    private const string CosmosHost = "AccountEndpoint=https://127.0.0.1:52081/;AccountKey=a2V5;";
    private const string ServiceBusHost = "Endpoint=sb://127.0.0.1:53672/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=a2V5;UseDevelopmentEmulator=true;";
    private const string SqlHost = "Server=127.0.0.1,54433;Database=orders;User Id=sa;Password=pw;TrustServerCertificate=True";
    private const string SqlNetwork = "Server=mssql,1433;Database=orders;User Id=sa;Password=pw;TrustServerCertificate=True";

    [Fact]
    public void Every_binding_kind_hands_the_app_the_same_settings_as_before()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<BoundFunctionAppDefinition>();

        Dictionary<string, string> settings = StartedEmulators().FunctionAppSettings(environment, "orders-func");

        Dictionary<string, string> expected = new()
        {
            ["AzureWebJobsFeatureFlags"] = "EnableWorkerIndexing",
            ["StorageAccountConnectionString"] = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=a2V5;BlobEndpoint=http://azurite:10000/devstoreaccount1;QueueEndpoint=http://azurite:10001/devstoreaccount1;TableEndpoint=http://azurite:10002/devstoreaccount1;",
            ["AzureWebJobsStorage"] = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=a2V5;BlobEndpoint=http://azurite:10000/devstoreaccount1;QueueEndpoint=http://azurite:10001/devstoreaccount1;TableEndpoint=http://azurite:10002/devstoreaccount1;",
            ["StorageBlobContainerName"] = "orders-blobs",
            ["StorageTableName"] = "orderstable",
            ["CosmosDbConnectionString"] = "AccountEndpoint=https://cosmos-emulator:8081/;AccountKey=a2V5;DisableServerCertificateValidation=True;",
            ["CosmosDatabaseName"] = "orders-db",
            ["CosmosContainerName"] = "orders-container",
            ["ServiceBusTriggerConnection"] = "Endpoint=sb://servicebus-emulator/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=a2V5;UseDevelopmentEmulator=true;",
            ["ServiceBusTriggerTopicName"] = "orders-in",
            ["ServiceBusTriggerSubscriptionName"] = "processing",
            ["ServiceBusReplyConnectionString"] = "Endpoint=sb://servicebus-emulator/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=a2V5;UseDevelopmentEmulator=true;",
            ["ServiceBusReplyTopicName"] = "orders-out",
            ["SqlConnectionString"] = SqlNetwork,
            ["SqlDatabaseName"] = "orders",
        };

        Assert.Equal(
            expected.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"),
            settings.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
    }

    /// <summary>
    /// What the run holds after the emulators started: each one publishes the address the test reaches and the one a
    /// peer container reaches, worked out the way the emulator components work it out.
    /// </summary>
    private static RunValues StartedEmulators()
    {
        DockerEndpointMap map = new();
        return new RunValues()
            .Publish(AzureResourceKinds.StorageAccountKind, "orders-storage",
                RunValues.Host(ValueNames.ConnectionString, StorageHost),
                RunValues.Network(ValueNames.ConnectionString, map.RewriteStorageForContainer(StorageHost)),
                RunValues.Value(AzureResourceKinds.BlobContainerNameValue, "orders-blobs"),
                RunValues.Value(AzureResourceKinds.TableNameValue, "orderstable"))
            .Publish(AzureResourceKinds.CosmosDbKind, "orders-cosmos",
                RunValues.Host(ValueNames.ConnectionString, CosmosHost),
                RunValues.Network(ValueNames.ConnectionString, map.RewriteCosmosForContainer(CosmosHost)),
                RunValues.Value(AzureResourceKinds.DatabaseNameValue, "orders-db"),
                RunValues.Value(AzureResourceKinds.ContainerNameValue, "orders-container"))
            .Publish(AzureResourceKinds.ServiceBusKind, "orders-bus",
                RunValues.Host(ValueNames.ConnectionString, ServiceBusHost),
                RunValues.Network(ValueNames.ConnectionString, map.RewriteServiceBusForContainer(ServiceBusHost)))
            .Publish(AzureResourceKinds.SqlDatabaseKind, "orders-sql",
                RunValues.Host(ValueNames.ConnectionString, SqlHost),
                RunValues.Network(ValueNames.ConnectionString, SqlNetwork),
                RunValues.Value(AzureResourceKinds.DatabaseNameValue, "orders"));
    }

    private sealed class OrdersStorageDefinition : DockerStorageAccountDefinition
    {
        public override StorageAccountIdentifier Identifier => "orders-storage";
    }

    private sealed class OrdersCosmosDefinition : DockerCosmosDbDefinition
    {
        public override CosmosDbIdentifier Identifier => "orders-cosmos";

        protected override string? PartitionKeyPath => "/orderId";
    }

    private sealed class OrdersBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "orders-bus";

        public DockerServiceBusEndpoint Incoming => DockerServiceBusEndpoint.TopicSubscription("orders-in", "processing");

        public DockerServiceBusEndpoint Outgoing => DockerServiceBusEndpoint.Topic("orders-out");

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
            => builder.AddNamespace("sbemulatorns", ns => ns
                .AddTopic("orders-in", topic => topic.AddSubscription("processing"))
                .AddTopic("orders-out"));
    }

    private sealed class OrdersSqlDefinition : DockerSqlDatabaseDefinition
    {
        public override SqlDatabaseIdentifier Identifier => "orders-sql";

        protected override string? DatabaseName => "orders";
    }

    private sealed class BoundFunctionAppDefinition : DockerFunctionAppDefinition
    {
        public override FunctionAppIdentifier Identifier => "orders-func";

        // Never started: the source only has to be declarable, and a directory that exists is.
        public override ContainerSource Source => ContainerSource.Directory(AppContext.BaseDirectory);

        protected override void Configure(DockerFunctionAppBuilder builder) => builder
            .UseStorageAccount<OrdersStorageDefinition>()
            .UseCosmosDb<OrdersCosmosDefinition>()
            .UseServiceBusTrigger<OrdersBusDefinition>(bus => bus.Incoming)
            .UseServiceBusReply<OrdersBusDefinition>(bus => bus.Outgoing)
            .UseSqlDatabase<OrdersSqlDefinition>();
    }
}
