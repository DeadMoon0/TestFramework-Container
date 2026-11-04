using System;
using System.Collections.Generic;
using System.Linq;
using TestFramework.Azure;
using TestFramework.Azure.Configuration;
using TestFramework.Azure.Identifier;
using TestFramework.Container.Sources;
using TestFramework.Core.Environment;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Exceptions;
using Xunit;

namespace TestFramework.Container.Azure.Tests;

/// <summary>
/// A Function App's own settings, described once by a map, are handed to its container from the environment: every
/// key accounted for, every resource one the environment serves, no key with two writers.
/// </summary>
public class AppConfigFunctionAppTests
{
    /// <summary>The settings file of an orders app, as it would be deployed: every address a production one.</summary>
    internal const string OrdersAppSettingsJson = """
        {
          "ServiceBus": {
            "ConnectionString": "Endpoint=sb://orders-prod.servicebus.windows.net/;SharedAccessKeyName=app;SharedAccessKey=cHJvZA==",
            "Entities": {
              "OrdersOut": { "EntityPath": "orders-out-prod" },
              "Errors": { "EntityPath": "orders-errors-prod" },
              "BillingIn": { "EntityPath": "orders-out-prod", "Subscription": "billing-prod" }
            }
          },
          "Storage": {
            "ConnectionString": "DefaultEndpointsProtocol=https;AccountName=ordersprod;AccountKey=cHJvZA==;EndpointSuffix=core.windows.net",
            "InvoiceContainer": "invoices-prod"
          },
          "Pricing": { "BaseUrl": "https://pricing.example.com/" },
          "Features": { "FastCheckout": "true" }
        }
        """;

    internal static AppSettings OrdersAppSettings => AppSettings.FromJson(OrdersAppSettingsJson, "orders appsettings.json");

    private const string ServiceBusHost = "Endpoint=sb://127.0.0.1:53672/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=a2V5;UseDevelopmentEmulator=true;";
    private const string StorageHost = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=a2V5;BlobEndpoint=http://127.0.0.1:51000/devstoreaccount1;QueueEndpoint=http://127.0.0.1:51001/devstoreaccount1;TableEndpoint=http://127.0.0.1:51002/devstoreaccount1;";

    [Fact]
    public void An_apps_settings_are_written_from_the_emulators_it_runs_against()
    {
        DockerAzureEnvironment environment = OrdersEnvironment().Include<OrdersFunctionAppDefinition>();

        Dictionary<string, string> settings = StartedEmulators(environment).FunctionAppSettings(environment, "orders-func");

        // Addresses: the emulators' own, as a container on the network reaches them - never the file's.
        Assert.StartsWith($"Endpoint=sb://{DockerAzureEnvironment.ServiceBusNetworkAlias}/", settings["ServiceBus__ConnectionString"], StringComparison.Ordinal);
        Assert.Contains($"BlobEndpoint=http://{DockerAzureEnvironment.AzuriteNetworkAlias}:10000/", settings["Storage__ConnectionString"], StringComparison.Ordinal);

        // Entities: the names the environment declares for the identifiers the map routes to.
        Assert.Equal("orders-out", settings["ServiceBus__Entities__OrdersOut__EntityPath"]);
        Assert.Equal("orders-errors", settings["ServiceBus__Entities__Errors__EntityPath"]);
        Assert.Equal("orders-out", settings["ServiceBus__Entities__BillingIn__EntityPath"]);
        Assert.Equal("billing", settings["ServiceBus__Entities__BillingIn__Subscription"]);

        // A unit by the name its storage definition declares.
        Assert.Equal("invoices", settings["Storage__InvoiceContainer"]);

        // A service no test reaches answers nowhere; behaviour is kept as the file has it.
        Assert.Equal(AppConfigBinding.UnreachableAddress, settings["Pricing__BaseUrl"]);
        Assert.Equal("true", settings["Features__FastCheckout"]);

        Assert.DoesNotContain(settings.Values, value => value.Contains("prod", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_key_the_map_does_not_account_for_refuses_the_definition_when_it_is_included()
    {
        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() =>
            OrdersEnvironment().Include<AppWithANewSettingDefinition>());

        Assert.Contains("'Reporting:BaseUrl'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void A_key_a_binding_also_writes_is_refused_whichever_is_declared_first()
    {
        FrameworkConfigurationException mapFirst = Assert.Throws<FrameworkConfigurationException>(() =>
            OrdersEnvironment().Include<MapThenBindingDefinition>());
        FrameworkConfigurationException bindingFirst = Assert.Throws<FrameworkConfigurationException>(() =>
            OrdersEnvironment().Include<BindingThenMapDefinition>());

        // The binding writes 'Storage__ConnectionString'; the app's settings have 'Storage:ConnectionString' - one setting.
        Assert.Contains("Storage", mapFirst.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains(nameof(OrdersAppMap), mapFirst.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains(nameof(OrdersAppMap), bindingFirst.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void A_key_also_set_by_hand_is_refused_whichever_is_declared_first()
    {
        FrameworkConfigurationException mapFirst = Assert.Throws<FrameworkConfigurationException>(() =>
            OrdersEnvironment().Include<MapThenHandSetDefinition>());
        FrameworkConfigurationException handSetFirst = Assert.Throws<FrameworkConfigurationException>(() =>
            OrdersEnvironment().Include<HandSetThenMapDefinition>());

        Assert.Contains("features__fastcheckout", mapFirst.FriendlyMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("features__fastcheckout", handSetFirst.FriendlyMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_app_is_mapped_by_one_map()
    {
        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() =>
            OrdersEnvironment().Include<TwoMapsDefinition>());

        Assert.Contains(nameof(OrdersAppMap), refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void A_resource_no_definition_declares_is_refused_when_the_run_is_planned()
    {
        DockerAzureEnvironment environment = new DockerAzureEnvironment()
            .Include<OrdersStorageDefinition>()
            .Include<OrdersFunctionAppDefinition>();

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => Plan(environment));

        Assert.Contains(nameof(OrdersAppMap), refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("'ServiceBus:ConnectionString'", refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("'orders-out-bus'", refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.NotEmpty(refusal.RecoverySteps);
    }

    [Fact]
    public void A_blob_container_the_storage_definition_does_not_declare_is_refused_when_the_run_is_planned()
    {
        DockerAzureEnvironment environment = OrdersEnvironment().Include<UndeclaredContainerFunctionAppDefinition>();

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => Plan(environment));

        Assert.Contains("'receipts'", refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("'orders-storage'", refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("invoices", refusal.AvailableOptions);
    }

    [Fact]
    public void A_queue_path_routed_to_an_identifier_declared_as_a_topic_is_refused_when_the_run_is_planned()
    {
        DockerAzureEnvironment environment = OrdersEnvironment().Include<WrongEntityKindFunctionAppDefinition>();

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => Plan(environment));

        Assert.Contains("'orders-out-bus'", refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("topic 'orders-out'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Another_apps_address_is_refused_when_the_run_is_planned()
    {
        DockerAzureEnvironment environment = OrdersEnvironment().Include<CallsAnotherAppDefinition>();

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => Plan(environment));

        Assert.Contains("'Billing:BaseUrl'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void The_resources_the_map_names_are_started_before_the_app()
    {
        DockerAzureEnvironment environment = OrdersEnvironment().Include<OrdersFunctionAppDefinition>();

        IReadOnlyCollection<EnvComponentIdentifier> components = Plan(environment);

        Assert.Contains(DockerAzureEnvironment.ServiceBusComponentId, components);
        Assert.Contains(DockerAzureEnvironment.AzuriteComponentId, components);
        Assert.Equal(["billing-in-bus", "orders-errors-bus", "orders-out-bus"], environment.UsedServiceBusIdentifiers.Order(StringComparer.Ordinal));
        Assert.Equal(["orders-storage"], environment.UsedStorageAccountIdentifiers);

        IReadOnlyList<EnvComponentIdentifier> appDependsOn = environment.GetComponent(DockerAzureEnvironment.FunctionAppComponentId).Dependencies;
        Assert.Contains(DockerAzureEnvironment.ServiceBusComponentId, appDependsOn);
        Assert.Contains(DockerAzureEnvironment.AzuriteComponentId, appDependsOn);
    }

    internal static DockerAzureEnvironment OrdersEnvironment()
        => new DockerAzureEnvironment()
            .Include<OrdersStorageDefinition>()
            .Include<OrdersBusEntities>();

    private static IReadOnlyCollection<EnvComponentIdentifier> Plan(DockerAzureEnvironment environment)
        => environment.ResolveComponents([], [new EnvironmentRequirement(AzureResourceKinds.FunctionApp, "orders-func")]);

    /// <summary>The run once the emulators have started: what the definitions declare, and what the emulators publish.</summary>
    private static RunValues StartedEmulators(DockerAzureEnvironment environment)
    {
        DockerEndpointMap map = new();
        RunValues values = RunValues.DeclaredBy(environment);
        foreach (string bus in new[] { "orders-out-bus", "orders-errors-bus", "billing-in-bus" })
        {
            values.Publish(AzureResourceKinds.ServiceBusKind, bus,
                RunValues.Host(ValueNames.ConnectionString, ServiceBusHost),
                RunValues.Network(ValueNames.ConnectionString, map.RewriteServiceBusForContainer(ServiceBusHost)));
        }

        return values.Publish(AzureResourceKinds.StorageAccountKind, "orders-storage",
            RunValues.Host(ValueNames.ConnectionString, StorageHost),
            RunValues.Network(ValueNames.ConnectionString, map.RewriteStorageForContainer(StorageHost)));
    }

    /// <summary>The orders app's settings layout, mapped once.</summary>
    internal sealed class OrdersAppMap : AppConfigMap
    {
        protected override void Map(AppConfigMapBuilder map) => map
            .ServiceBusConnection("ServiceBus:ConnectionString", _ => "orders-out-bus")
            .ServiceBusEntityPath("ServiceBus:Entities:{entity}:EntityPath", match => match["entity"] switch
            {
                "OrdersOut" => AzureServiceBusEntity.Topic("orders-out-bus"),
                "Errors" => AzureServiceBusEntity.Queue("orders-errors-bus"),
                _ => AzureServiceBusEntity.Topic("billing-in-bus"),
            })
            .ServiceBusSubscriptionName("ServiceBus:Entities:{entity}:Subscription", _ => "billing-in-bus")
            .BlobConnection("Storage:ConnectionString", _ => "orders-storage")
            .BlobContainerName("Storage:InvoiceContainer", _ => ("orders-storage", "invoices"))
            .Unreachable("Pricing:BaseUrl")
            .Keep("Features:FastCheckout");
    }

    internal sealed class OrdersStorageDefinition : DockerStorageAccountDefinition
    {
        public override StorageAccountIdentifier Identifier => "orders-storage";

        // A storage identifier the run answers for: one that names nothing declares no configuration at all.
        protected override string? BlobContainerName => "invoices";

        protected override void ConfigureStorage(DockerStorageAccountBuilder storage) => storage.BlobContainer("invoices");
    }

    /// <summary>Three identifiers, one entity each, declared in one place with the topology that creates them.</summary>
    internal sealed class OrdersBusEntities : DockerServiceBusEntitiesDefinition
    {
        protected override void ConfigureEntities(DockerServiceBusEntitiesBuilder entities) => entities
            .Topic("orders-out-bus", "orders-out")
            .Subscription("billing-in-bus", "orders-out", "billing")
            .Queue("orders-errors-bus", "orders-errors");

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
            => builder.AddNamespace("sbemulatorns", ns => ns
                .AddTopic("orders-out", topic => topic.AddSubscription("billing"))
                .AddQueue("orders-errors"));
    }

    private abstract class OrdersFunctionApp : DockerFunctionAppDefinition
    {
        public override FunctionAppIdentifier Identifier => "orders-func";

        // Never started: the source only has to be declarable, and a directory that exists is.
        public override ContainerSource Source => ContainerSource.Directory(AppContext.BaseDirectory);
    }

    private sealed class OrdersFunctionAppDefinition : OrdersFunctionApp
    {
        protected override void Configure(DockerFunctionAppBuilder builder) => builder.UseAppConfig<OrdersAppMap>(OrdersAppSettings);
    }

    private sealed class AppWithANewSettingDefinition : OrdersFunctionApp
    {
        protected override void Configure(DockerFunctionAppBuilder builder)
            => builder.UseAppConfig<OrdersAppMap>(AppSettings.From(
                new Dictionary<string, string>(OrdersAppSettings.Values) { ["Reporting:BaseUrl"] = "https://reporting.example.com/" },
                "orders appsettings.json with a new key"));
    }

    private sealed class MapThenBindingDefinition : OrdersFunctionApp
    {
        protected override void Configure(DockerFunctionAppBuilder builder) => builder
            .UseAppConfig<OrdersAppMap>(OrdersAppSettings)
            .UseStorageAccount<OrdersStorageDefinition>(new FunctionAppStorageAccountBinding { ConnectionSettingName = "Storage__ConnectionString" });
    }

    private sealed class BindingThenMapDefinition : OrdersFunctionApp
    {
        protected override void Configure(DockerFunctionAppBuilder builder) => builder
            .UseStorageAccount<OrdersStorageDefinition>(new FunctionAppStorageAccountBinding { ConnectionSettingName = "Storage__ConnectionString" })
            .UseAppConfig<OrdersAppMap>(OrdersAppSettings);
    }

    private sealed class MapThenHandSetDefinition : OrdersFunctionApp
    {
        protected override void Configure(DockerFunctionAppBuilder builder) => builder
            .UseAppConfig<OrdersAppMap>(OrdersAppSettings)
            .WithAppSetting("FEATURES__FASTCHECKOUT", "false");
    }

    private sealed class HandSetThenMapDefinition : OrdersFunctionApp
    {
        protected override void Configure(DockerFunctionAppBuilder builder) => builder
            .WithAppSetting("Features__FastCheckout", "false")
            .UseAppConfig<OrdersAppMap>(OrdersAppSettings);
    }

    private sealed class TwoMapsDefinition : OrdersFunctionApp
    {
        protected override void Configure(DockerFunctionAppBuilder builder) => builder
            .UseAppConfig<OrdersAppMap>(OrdersAppSettings)
            .UseAppConfig<OrdersAppMap>(OrdersAppSettings);
    }

    private sealed class ReceiptsMap : AppConfigMap
    {
        protected override void Map(AppConfigMapBuilder map) => map
            .BlobConnection("Storage:ConnectionString", _ => "orders-storage")
            .BlobContainerName("Storage:ReceiptContainer", _ => ("orders-storage", "receipts"));
    }

    private sealed class UndeclaredContainerFunctionAppDefinition : OrdersFunctionApp
    {
        protected override void Configure(DockerFunctionAppBuilder builder) => builder.UseAppConfig<ReceiptsMap>(AppSettings.From(
            new Dictionary<string, string> { ["Storage:ConnectionString"] = "UseDevelopmentStorage=true", ["Storage:ReceiptContainer"] = "receipts" },
            "receipts settings"));
    }

    private sealed class QueuePathMap : AppConfigMap
    {
        protected override void Map(AppConfigMapBuilder map) => map
            .ServiceBusEntityPath("ServiceBus:OrdersQueue", _ => AzureServiceBusEntity.Queue("orders-out-bus"));
    }

    private sealed class WrongEntityKindFunctionAppDefinition : OrdersFunctionApp
    {
        protected override void Configure(DockerFunctionAppBuilder builder) => builder.UseAppConfig<QueuePathMap>(AppSettings.From(
            new Dictionary<string, string> { ["ServiceBus:OrdersQueue"] = "orders" },
            "queue settings"));
    }

    private sealed class BillingAppMap : AppConfigMap
    {
        protected override void Map(AppConfigMapBuilder map) => map.FunctionAppBaseUrl("Billing:BaseUrl", _ => "billing-func");
    }

    private sealed class CallsAnotherAppDefinition : OrdersFunctionApp
    {
        protected override void Configure(DockerFunctionAppBuilder builder) => builder.UseAppConfig<BillingAppMap>(AppSettings.From(
            new Dictionary<string, string> { ["Billing:BaseUrl"] = "https://billing.example.com/" },
            "billing settings"));
    }
}
