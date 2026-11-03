using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using System.Reflection;
using TestFramework.Azure.DB.CosmosDb;
using TestFramework.Azure.FunctionApp;
using TestFramework.Azure;
using TestFramework.Azure.Configuration;
using TestFramework.Azure.Configuration.SpecificConfigs;
using TestFramework.Azure.DB.SqlDatabase;
using TestFramework.Azure.Identifier;
using TestFramework.Azure.ServiceBus;
using TestFramework.Azure.StorageAccount.Blob;
using TestFramework.Azure.StorageAccount.Table;
using TestFramework.Azure.Trigger.IsLive;
using TestFramework.Container.Azure;
using TestFramework.Container.Sources;
using TestFramework.Container.Azure.Contracts;
using TestFramework.Azure.Extensions;
using TestFramework.Config;
using TestFramework.Core.Artifacts;
using TestFramework.Core.Debugger;
using TestFramework.Core.Environment;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Exceptions;
using TestFramework.Core.Logging;
using TestFramework.Core.Steps;
using TestFramework.Core.Variables;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
namespace TestFramework.Container.Azure.Tests;

public class DockerAzureEnvironmentTests
{
    [Fact]
    public void ResolveComponents_MapsArtifactsToDockerAzureComponents()
    {
        DockerAzureEnvironment environment = new();
        ArtifactInstanceGeneric[] artifacts =
        [
            CreateArtifactInstance<StorageAccountBlobArtifactDescriber, StorageAccountBlobArtifactData, StorageAccountBlobArtifactReference>(
                new StorageAccountBlobArtifactDescriber(),
                "blob",
                new StorageAccountBlobArtifactReference("storage", Var.Const("path")),
                new StorageAccountBlobArtifactData([], [])),
            CreateArtifactInstance<CosmosDbItemArtifactDescriber<TestCosmosItem>, CosmosDbItemArtifactData<TestCosmosItem>, CosmosDbItemArtifactReference<TestCosmosItem>>(
                new CosmosDbItemArtifactDescriber<TestCosmosItem>(),
                "cosmos",
                AzureExt.Artifact.DB.CosmosDbRef<TestCosmosItem>("cosmos", Var.Const("id"), Var.Const(new Microsoft.Azure.Cosmos.PartitionKey("tenant-1"))),
                new CosmosDbItemArtifactData<TestCosmosItem>(new TestCosmosItem("id", "tenant-1"))),
            CreateArtifactInstance<SqlDatabaseRowArtifactDescriber<TestRow>, SqlDatabaseRowArtifactData<TestRow>, SqlDatabaseRowArtifactReference<TestRow>>(
                new SqlDatabaseRowArtifactDescriber<TestRow>(),
                "sql",
                new SqlDatabaseRowArtifactReference<TestRow>("sql", Var.Const("42")),
                new SqlDatabaseRowArtifactData<TestRow>(new TestRow()))
        ];

        IReadOnlyCollection<EnvComponentIdentifier> result = environment.ResolveComponents(artifacts, []);

        Assert.Contains(DockerAzureEnvironment.AzuriteComponentId, result);
        Assert.Contains(DockerAzureEnvironment.CosmosDbComponentId, result);
        Assert.Contains(DockerAzureEnvironment.MsSqlComponentId, result);
        Assert.Contains("storage", environment.UsedStorageAccountIdentifiers);
        Assert.Contains("cosmos", environment.UsedCosmosDbIdentifiers);
        Assert.Contains("sql", environment.UsedSqlDatabaseIdentifiers);

        Dictionary<string, string> cosmosPartitionKeyPaths = (Dictionary<string, string>)typeof(DockerAzureEnvironment)
            .GetProperty("CosmosPartitionKeyPaths", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(environment)!;
        Assert.Equal("/PartitionKey", cosmosPartitionKeyPaths["cosmos"]);
    }

    [Fact]
    public void AnArtifactFromAnotherPackage_StartsNoEmulator_EvenWithAnIdentifierProperty()
    {
        // Matching on a property name made any reference with an 'Identifier' a storage account, and Azurite started
        // for an artifact that had nothing to do with Azure.
        DockerAzureEnvironment environment = new();
        ArtifactInstanceGeneric[] artifacts =
        [
            CreateArtifactInstance<ForeignDescriber, ForeignData, ForeignReference>(new ForeignDescriber(), "foreign", new ForeignReference(), new ForeignData()),
        ];

        IReadOnlyCollection<EnvComponentIdentifier> result = environment.ResolveComponents(artifacts, []);

        Assert.DoesNotContain(DockerAzureEnvironment.AzuriteComponentId, result);
        Assert.DoesNotContain(DockerAzureEnvironment.MsSqlComponentId, result);
        Assert.Empty(environment.UsedStorageAccountIdentifiers);
        Assert.Empty(environment.UsedSqlDatabaseIdentifiers);
    }

    [Fact]
    public void IncludingNothing_IsRefusedAtTheCallThatDidIt()
        => Assert.Throws<ArgumentNullException>(() => new DockerAzureEnvironment().Include(null!));

    [Fact]
    public void ResolveComponents_IncludeOnlyDoesNotForceServiceBusComponent()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<TestServiceBusDefinition>();

        IReadOnlyCollection<EnvComponentIdentifier> result = environment.ResolveComponents([], []);

        Assert.DoesNotContain(DockerAzureEnvironment.ServiceBusComponentId, result);
        Assert.DoesNotContain("bus", environment.UsedServiceBusIdentifiers);
    }

    [Fact]
    public void ResolveComponents_MapsOpenGenericTableArtifactsToAzurite()
    {
        DockerAzureEnvironment environment = new();
        ArtifactInstanceGeneric[] artifacts =
        [
            CreateArtifactInstance<StorageAccountTableEntityArtifactDescriber<TestTableEntity>, StorageAccountTableEntityArtifactData<TestTableEntity>, StorageAccountTableEntityArtifactReference<TestTableEntity>>(
                new StorageAccountTableEntityArtifactDescriber<TestTableEntity>(),
                "table",
                new StorageAccountTableEntityArtifactReference<TestTableEntity>("table-storage", Var.Const("table"), Var.Const("pk"), Var.Const("rk")),
                new StorageAccountTableEntityArtifactData<TestTableEntity>(new TestTableEntity()))
        ];

        IReadOnlyCollection<EnvComponentIdentifier> result = environment.ResolveComponents(artifacts, []);

        Assert.Contains(DockerAzureEnvironment.AzuriteComponentId, result);
        Assert.Contains("table-storage", environment.UsedStorageAccountIdentifiers);
    }

    [Fact]
    public void TwoRunsFromOneEnvironment_EachSeeOnlyWhatTheyThemselvesRequire()
    {
        // One run asks for storage, the other for a bus. On a shared instance the second resolution used to
        // replace the first's - so a run could start or purge emulators for what another run required.
        DockerAzureEnvironment shared = DockerAzureEnvironment.For<TestStorageDefinition>().Include<FluentServiceBusDefinition>().UseResetMode(AzureResetMode.None);
        DockerAzureEnvironment storageRun = (DockerAzureEnvironment)shared.CreateForRun();
        DockerAzureEnvironment busRun = (DockerAzureEnvironment)shared.CreateForRun();

        storageRun.ResolveComponents([], ((IHasEnvironmentRequirements)new IsLiveTriggers().Blob("storage")).GetEnvironmentRequirements(null!));
        busRun.ResolveComponents([], ((IHasEnvironmentRequirements)new ServiceBusSendTrigger("bus", new ServiceBusMessage("payload"))).GetEnvironmentRequirements(null!));

        Assert.Equal(["storage"], storageRun.UsedStorageAccountIdentifiers);
        Assert.Empty(storageRun.UsedServiceBusIdentifiers);
        Assert.Equal(["bus"], busRun.UsedServiceBusIdentifiers);
        Assert.Empty(busRun.UsedStorageAccountIdentifiers);

        // The description took part in neither run, and each run kept what was configured on it.
        Assert.Empty(shared.UsedStorageAccountIdentifiers);
        Assert.Empty(shared.UsedServiceBusIdentifiers);
        Assert.Equal(AzureResetMode.None, typeof(DockerAzureEnvironment).GetMethod("GetResetMode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(busRun, []));
    }

    [Fact]
    public void ResolveComponents_MapsServiceBusStepRequirementsWithoutArtifacts()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<FluentServiceBusDefinition>();
        ServiceBusSendTrigger trigger = new("bus", new ServiceBusMessage("payload"));

        IReadOnlyCollection<EnvComponentIdentifier> result = environment.ResolveComponents([], ((IHasEnvironmentRequirements)trigger).GetEnvironmentRequirements(null!));

        Assert.Contains(DockerAzureEnvironment.ServiceBusComponentId, result);
        Assert.Contains("bus", environment.UsedServiceBusIdentifiers);
    }

    [Fact]
    public void ResolveComponents_MapsIsLiveStepRequirementsWithoutArtifacts()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<MinimalFunctionAppDefinition>();
        var functionStep = new IsLiveTriggers().FunctionApp("func");
        var blobStep = new IsLiveTriggers().Blob("storage");
        var cosmosStep = new IsLiveTriggers().CosmosDb("cosmos");
        var sqlStep = new IsLiveTriggers().SqlDatabase("sql");

        List<EnvironmentRequirement> requirements = [];
        requirements.AddRange(((IHasEnvironmentRequirements)functionStep).GetEnvironmentRequirements(null!));
        requirements.AddRange(((IHasEnvironmentRequirements)blobStep).GetEnvironmentRequirements(null!));
        requirements.AddRange(((IHasEnvironmentRequirements)cosmosStep).GetEnvironmentRequirements(null!));
        requirements.AddRange(((IHasEnvironmentRequirements)sqlStep).GetEnvironmentRequirements(null!));

        IReadOnlyCollection<EnvComponentIdentifier> result = environment.ResolveComponents([], requirements);

        Assert.Contains(DockerAzureEnvironment.FunctionAppComponentId, result);
        Assert.Contains(DockerAzureEnvironment.AzuriteComponentId, result);
        Assert.Contains(DockerAzureEnvironment.CosmosDbComponentId, result);
        Assert.Contains(DockerAzureEnvironment.MsSqlComponentId, result);
        Assert.Contains("func", environment.UsedFunctionAppIdentifiers);
    }

    [Fact]
    public void ResolveComponents_ForAddsTypedFunctionAppDefinitionsAndDependencies()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<TestFunctionAppDefinition>();
        var functionStep = new IsLiveTriggers().FunctionApp("func");

        IReadOnlyCollection<EnvComponentIdentifier> result = environment.ResolveComponents([], ((IHasEnvironmentRequirements)functionStep).GetEnvironmentRequirements(null!));

        Assert.Contains(DockerAzureEnvironment.FunctionAppComponentId, result);
        Assert.Contains(DockerAzureEnvironment.AzuriteComponentId, result);
        Assert.Contains(DockerAzureEnvironment.CosmosDbComponentId, result);
        Assert.Contains(DockerAzureEnvironment.ServiceBusComponentId, result);
        Assert.Contains("func", environment.UsedFunctionAppIdentifiers);
        Assert.Contains("storage", environment.UsedStorageAccountIdentifiers);
        Assert.Contains("cosmos", environment.UsedCosmosDbIdentifiers);
        Assert.Contains("bus", environment.UsedServiceBusIdentifiers);

        IReadOnlyCollection<DockerFunctionAppRegistration> registrations = (IReadOnlyCollection<DockerFunctionAppRegistration>)typeof(DockerAzureEnvironment)
            .GetMethod("GetFunctionAppRegistrations", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(environment, [])!;
        DockerFunctionAppRegistration registration = Assert.Single(registrations);
        Assert.Equal("func", registration.Identifier);
        Assert.Equal(ContainerSourceKind.Directory, registration.Source.Kind);
    }

    [Fact]
    public void ForFunctionAppWithCommonBindings_AddsCommonLocalStackWithoutCustomDefinition()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.ForFunctionAppWithCommonBindings<TestStorageDefinition, TestCosmosDefinition, TestServiceBusDefinition>("func-inline", ContainerSource.Directory(AppContext.BaseDirectory), d => d.Trigger, d => d.Reply);
        var functionStep = new IsLiveTriggers().FunctionApp("func-inline");

        IReadOnlyCollection<EnvComponentIdentifier> result = environment.ResolveComponents([], ((IHasEnvironmentRequirements)functionStep).GetEnvironmentRequirements(null!));

        Assert.Contains(DockerAzureEnvironment.FunctionAppComponentId, result);
        Assert.Contains(DockerAzureEnvironment.AzuriteComponentId, result);
        Assert.Contains(DockerAzureEnvironment.CosmosDbComponentId, result);
        Assert.Contains(DockerAzureEnvironment.ServiceBusComponentId, result);
        Assert.Contains("func-inline", environment.UsedFunctionAppIdentifiers);
    }

    [Fact]
    public async Task ResolveComponents_FormatsResolutionSummaryWithIdentifiersAndContracts()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<ContractLoggingFunctionAppDefinition>();
        var functionStep = new IsLiveTriggers().FunctionApp("func-contract");

        environment.ResolveComponents([], ((IHasEnvironmentRequirements)functionStep).GetEnvironmentRequirements(null!));

        RecordingRunDebugger debugger = new();
        ScopedLogger logger = CreateLogger(debugger);
        typeof(DockerAzureEnvironment)
            .GetMethod("LogPendingResolutionSummary", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(environment, [logger]);

        Assert.True(await debugger.WaitForLogAsync(entry => DebugLogTemplate.Render(entry).Contains("Docker Azure resolution: components", StringComparison.Ordinal)), "Resolution summary was not logged.");
        Assert.True(await debugger.WaitForLogAsync(entry => DebugLogTemplate.Render(entry).Contains("Function Apps: func-contract", StringComparison.Ordinal)), "Function App identifiers were not logged.");
        Assert.True(await debugger.WaitForLogAsync(entry => DebugLogTemplate.Render(entry).Contains("Service Bus: bus", StringComparison.Ordinal)), "Service Bus identifiers were not logged.");
        Assert.True(await debugger.WaitForLogAsync(entry => DebugLogTemplate.Render(entry).Contains("functionapp:func-contract <= servicebus:bus", StringComparison.Ordinal)), "Contract edge was not logged.");
    }

    [Fact]
    public void ResolveComponents_ForAppliesServiceBusTopologyPathFromDependencies()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<TestFunctionAppDefinition>();
        var functionStep = new IsLiveTriggers().FunctionApp("func");

        IReadOnlyCollection<EnvComponentIdentifier> result = environment.ResolveComponents([], ((IHasEnvironmentRequirements)functionStep).GetEnvironmentRequirements(null!));

        Assert.Contains(DockerAzureEnvironment.ServiceBusComponentId, result);
        Assert.Contains("bus", environment.UsedServiceBusIdentifiers);

        string topologyPath = (string)typeof(DockerAzureEnvironment)
            .GetMethod("GetServiceBusTopologyConfigPath", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(environment, [])!;
        Assert.Equal(Path.Combine("TestTopology", "servicebus.json"), topologyPath);
    }

    [Fact]
    public void FunctionAppEnvComponent_BuildsAppSettingsFromDefinitionResourceBindings()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<TestFunctionAppDefinition>();

        object descriptor = typeof(DockerAzureEnvironment)
            .GetMethod("GetRequiredFunctionAppDescriptor", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(environment, [new FunctionAppIdentifier("func")])!;

        // Declared the way a person declares a resource - as configuration - rather than by registering a
        // store. A store is not a channel any more: what a run knows about a resource is its resource values,
        // and those are what BuildAppSettings reads through.
        using ServiceProvider serviceProvider = ConfigInstance.Create()
            .LoadAzureConfig()
            .OverrideConfig(new Dictionary<string, string?>
            {
                ["StorageAccount:storage:ConnectionString"] = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=key=;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1;QueueEndpoint=http://127.0.0.1:10001/devstoreaccount1;TableEndpoint=http://127.0.0.1:10002/devstoreaccount1;",
                ["StorageAccount:storage:BlobContainerName"] = "blob-container",
                ["StorageAccount:storage:TableName"] = "table-container",
                ["CosmosDb:cosmos:ConnectionString"] = "AccountEndpoint=https://localhost:8081/;AccountKey=key=;",
                ["CosmosDb:cosmos:DatabaseName"] = "test-db",
                ["CosmosDb:cosmos:ContainerName"] = "test-container",
                ["ServiceBus:bus:ConnectionString"] = "Endpoint=sb://localhost/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=key=;",
                ["ServiceBus:bus:RequiresSession"] = "false",
                ["SqlDatabase:sql:ConnectionString"] = "Server=mssql,1433;Database=orders;User Id=sa;Password=pw;TrustServerCertificate=True",
                ["SqlDatabase:sql:DatabaseName"] = "orders",
            })
            .BuildServiceProvider();

        Dictionary<string, string> settings = (Dictionary<string, string>)typeof(DockerAzureEnvironment).Assembly
            .GetType("TestFramework.Container.Azure.Components.FunctionAppEnvComponent")!
            .GetMethod("BuildAppSettings", BindingFlags.Static | BindingFlags.NonPublic)!
            // A detached context: the declared entries above are the whole point of this case, and a context
            // with no run resolves them straight through. A real run publishes over them.
            .Invoke(null, [environment, RunContext.Detached(serviceProvider), descriptor, null])!;

        Assert.Contains(DockerAzureEnvironment.AzuriteNetworkAlias, settings["StorageAccountConnectionString"]);
        Assert.Equal(settings["StorageAccountConnectionString"], settings["AzureWebJobsStorage"]);
        Assert.DoesNotContain("accountkey=\"", settings["StorageAccountConnectionString"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("table-container", settings["StorageTableName"]);
        Assert.Equal("blob-container", settings["StorageBlobContainerName"]);
        Assert.Contains(DockerAzureEnvironment.CosmosDbNetworkAlias, settings["CosmosDbConnectionString"]);
        Assert.DoesNotContain("accountkey=\"", settings["CosmosDbConnectionString"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("test-db", settings["CosmosDatabaseName"]);
        Assert.Equal("test-container", settings["CosmosContainerName"]);
        Assert.Contains($"endpoint=sb://{DockerAzureEnvironment.ServiceBusNetworkAlias}/", settings["ServiceBusTriggerConnection"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("processing-topic", settings["ServiceBusTriggerTopicName"]);
        Assert.Equal("processing-subscription", settings["ServiceBusTriggerSubscriptionName"]);
        Assert.Contains($"endpoint=sb://{DockerAzureEnvironment.ServiceBusNetworkAlias}/", settings["ServiceBusReplyConnectionString"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("processing-topic", settings["ServiceBusReplyTopicName"]);
        Assert.Equal("Server=mssql,1433;Database=orders;User Id=sa;Password=pw;TrustServerCertificate=True", settings["SqlConnectionString"]);
        Assert.Equal("orders", settings["SqlDatabaseName"]);
        Assert.DoesNotContain(FunctionAppResourceSettingNames.StorageIdentifier, settings.Keys);
        Assert.DoesNotContain(FunctionAppResourceSettingNames.CosmosIdentifier, settings.Keys);
        Assert.DoesNotContain(FunctionAppResourceSettingNames.ServiceBusTriggerIdentifier, settings.Keys);
        Assert.DoesNotContain(FunctionAppResourceSettingNames.ServiceBusReplyIdentifier, settings.Keys);
    }

    /// <summary>
    /// A Function App nobody wrote a configuration entry for is declared by its definition.
    /// </summary>
    /// <remarks>
    /// Asserted on the environment's own declarations rather than on a store, because a store is not how a
    /// run learns anything any more. This used to pass while the run could not read a word of it: the
    /// default reached a store, the store reached nobody, and no test noticed because every fixture in the
    /// family also wrote the entry into configuration.
    /// </remarks>
    [Fact]
    public void ADefinitionDeclaresTheFunctionAppNobodyConfigured()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<SynthesizedFunctionAppDefinition>();

        // Deliberately not resolved first: a run composes its resources before any step has run, so a
        // declaration that needed resolution would arrive too late to be one.
        IReadOnlyDictionary<ValueKey, string> declared = DeclaredValues(environment, AzureResourceKinds.FunctionApp, "auto-func");

        Assert.Equal("http://localhost/", declared[new ValueKey(ValueNames.BaseUrl, ResourceVantage.Host)]);

        // No keys declared: the container publishes the keys it was started with, so a declared one could only
        // ever be a second, drifting copy.
        Assert.False(declared.ContainsKey(new ValueKey(AzureResourceKinds.CodeValue)));
        Assert.False(declared.ContainsKey(new ValueKey(AzureResourceKinds.AdminCodeValue)));
    }

    /// <summary>
    /// A Function App can bind several resources of one kind, each under its own setting names.
    /// </summary>
    /// <remarks>
    /// A second binding of a kind used to replace the first without a word, and the host started without the
    /// setting the dropped binding wrote.
    /// </remarks>
    [Fact]
    public void ASecondBindingOfAKindIsAddedNotSwapped()
    {
        DockerFunctionAppBuilder builder = new DockerFunctionAppBuilder()
            .UseServiceBusTrigger<TestServiceBusDefinition>(_ => DockerServiceBusEndpoint.TopicSubscription("steps", "default"),
                new FunctionAppServiceBusTriggerBinding { EntitySettingName = "StepsTopic", SubscriptionSettingName = "StepsSubscription" })
            .UseServiceBusTrigger<TestServiceBusDefinition>(_ => DockerServiceBusEndpoint.TopicSubscription("channel-out", "mock"),
                new FunctionAppServiceBusTriggerBinding { EntitySettingName = "MockTopic", SubscriptionSettingName = "MockSubscription" })
            .UseStorageAccount<TestStorageDefinition>(new FunctionAppStorageAccountBinding { ConnectionSettingName = "DefaultStorage" })
            .UseStorageAccount<TestStorageDefinition>(new FunctionAppStorageAccountBinding { ConnectionSettingName = "MapsStorage" });

        Assert.Equal(4, builder.ResourceBindings.Count);
    }

    /// <summary>
    /// Two bindings that would write different values into one app setting are refused when they are declared.
    /// </summary>
    [Fact]
    public void TwoBindingsWritingDifferentValuesIntoOneSettingAreRefused()
    {
        DockerFunctionAppBuilder builder = new DockerFunctionAppBuilder()
            .UseServiceBusTrigger<TestServiceBusDefinition>(_ => DockerServiceBusEndpoint.TopicSubscription("steps", "default"));

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() =>
            builder.UseServiceBusTrigger<TestServiceBusDefinition>(_ => DockerServiceBusEndpoint.TopicSubscription("channel-out", "mock")));

        Assert.Contains("is bound twice with different values", refusal.Message);
    }

    /// <summary>
    /// The secrets file a Functions host container starts with holds the keys the definition declares.
    /// </summary>
    [Fact]
    public void TheHostSecretsFileCarriesTheDefinitionsKeys()
    {
        SynthesizedFunctionAppDefinition definition = new();
        FunctionAppKeys keys = FunctionAppKeys.Declared("auto-func", definition.Code, definition.AdminCode);

        Newtonsoft.Json.Linq.JObject secrets = Newtonsoft.Json.Linq.JObject.Parse(System.Text.Encoding.UTF8.GetString(keys.ToHostSecretsFile("auto-func")));

        Assert.Equal(definition.AdminCode, (string?)secrets["masterKey"]!["value"]);
        Assert.False((bool)secrets["masterKey"]!["encrypted"]!);
        Assert.Equal("default", (string?)secrets["functionKeys"]![0]!["name"]);
        Assert.Equal(definition.Code, (string?)secrets["functionKeys"]![0]!["value"]);
    }

    /// <summary>
    /// A run reads a definition's names for a Cosmos container that only exists in a container.
    /// </summary>
    /// <remarks>
    /// The end of it: the record comes back through the one reader, built by the shape that owns it, from
    /// values the environment declared. The address is a placeholder here and is meant to be - a real run
    /// publishes over it while the emulator starts.
    /// </remarks>
    [Fact]
    public void ARunReadsWhatTheCosmosDefinitionNamed()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<DefaultedCosmosDefinition>();

        using ServiceProvider services = ConfigInstance.Create()
            .LoadAzureConfig()
            .AddService(registered => registered.AddSingleton<IResourceNodeSource>(environment))
            .BuildServiceProvider();

        CosmosDbConfig config = RunContext.Detached(services).Configured<CosmosDbConfig>("cosmos-default");

        Assert.Equal("test-db", config.DatabaseName);
        Assert.Equal("test-container", config.ContainerName);
    }

    private static IReadOnlyDictionary<ValueKey, string> DeclaredValues(IResourceNodeSource source, string kind, string identifier)
    {
        ResourceNode node = Assert.Single(source.Nodes.Where(candidate =>
            string.Equals(candidate.KindName, kind, StringComparison.Ordinal)
            && string.Equals(candidate.Identifier, identifier, StringComparison.Ordinal)));

        return node.DeclaredValues;
    }

    [Fact]
    public void DockerEndpointMap_StorageForContainer_RewritesEndpointsAndUnquotesAccountKey()
    {
        string connectionString = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=key=;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1;QueueEndpoint=http://127.0.0.1:10001/devstoreaccount1;TableEndpoint=http://127.0.0.1:10002/devstoreaccount1;";

        object endpointMap = Activator.CreateInstance(typeof(DockerAzureEnvironment).Assembly
            .GetType("TestFramework.Container.Azure.DockerEndpointMap")!, nonPublic: true)!;

        string rewritten = endpointMap.GetType()
            .GetMethod("RewriteStorageForContainer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(endpointMap, [connectionString])!
            .ToString()!;

        Assert.Contains($"BlobEndpoint=http://{DockerAzureEnvironment.AzuriteNetworkAlias}:10000", rewritten, StringComparison.Ordinal);
        Assert.Contains($"QueueEndpoint=http://{DockerAzureEnvironment.AzuriteNetworkAlias}:10001", rewritten, StringComparison.Ordinal);
        Assert.Contains($"TableEndpoint=http://{DockerAzureEnvironment.AzuriteNetworkAlias}:10002", rewritten, StringComparison.Ordinal);
        Assert.Contains("DefaultEndpointsProtocol=http", rewritten, StringComparison.Ordinal);
        Assert.Contains("AccountName=devstoreaccount1", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("accountkey=\"", rewritten, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DockerEndpointMap_CosmosForContainer_RewritesEndpointAndUnquotesAccountKey()
    {
        string connectionString = "AccountEndpoint=https://localhost:8081/;AccountKey=key=;";

        object endpointMap = Activator.CreateInstance(typeof(DockerAzureEnvironment).Assembly
            .GetType("TestFramework.Container.Azure.DockerEndpointMap")!, nonPublic: true)!;

        string rewritten = endpointMap.GetType()
            .GetMethod("RewriteCosmosForContainer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(endpointMap, [connectionString])!
            .ToString()!;

        Assert.Contains($"AccountEndpoint=https://{DockerAzureEnvironment.CosmosDbNetworkAlias}:8081/", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("accountkey=\"", rewritten, StringComparison.OrdinalIgnoreCase);

        // An app in a container cannot trust the emulator's self-signed certificate; without this every Cosmos call
        // it makes fails the TLS handshake.
        Assert.Contains("DisableServerCertificateValidation=True", rewritten, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DockerEndpointMap_ServiceBusForContainer_UsesAliasAndContainerPort()
    {
        string connectionString = "Endpoint=sb://localhost:19123/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=key=;UseDevelopmentEmulator=true;";

        object endpointMap = Activator.CreateInstance(typeof(DockerAzureEnvironment).Assembly
            .GetType("TestFramework.Container.Azure.DockerEndpointMap")!, nonPublic: true)!;

        string rewritten = endpointMap.GetType()
            .GetMethod("RewriteServiceBusForContainer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(endpointMap, [connectionString])!
            .ToString()!;

        Assert.Contains($"Endpoint=sb://{DockerAzureEnvironment.ServiceBusNetworkAlias}/", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain(":19123/", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("amqp://", rewritten, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UseDevelopmentEmulator=true", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void ConnectionStringGuards_AcceptsValidServiceBusEmulatorConnectionString()
    {
        InvokeEnsureServiceBus("Endpoint=sb://localhost/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=key=;UseDevelopmentEmulator=true;");
    }

    [Fact]
    public void ConnectionStringGuards_RejectsNonLocalTargets()
    {
        AssertInnerInvalidOperation(() => InvokeEnsureAzurite("AccountName=devstoreaccount1;BlobEndpoint=https://prod.example/;"));
        AssertInnerInvalidOperation(() => InvokeEnsureServiceBus("Endpoint=sb://prod.servicebus.windows.net/;"));
        AssertInnerInvalidOperation(() => InvokeEnsureCosmos("AccountEndpoint=https://prod.documents.azure.com:443/;AccountKey=abc;"));
        AssertInnerInvalidOperation(() => InvokeEnsureSql("Server=tcp:prod.database.windows.net,1433;Database=main;User Id=sa;Password=Secret123!;TrustServerCertificate=True"));
    }

    [Fact]
    public void ServiceBusConfigLocator_ResolvesOutputRelativeFile()
    {
        string relative = Path.Combine("TestTopology", $"locator-{Guid.NewGuid():N}.json");
        string written = Path.Combine(AppContext.BaseDirectory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(written)!);
        File.WriteAllText(written, "{}");

        try
        {
            Assert.Equal(Path.GetFullPath(written), Path.GetFullPath(InvokeServiceBusConfigLocator(relative)));
        }
        finally
        {
            File.Delete(written);
        }
    }

    [Fact]
    public void AServiceBusNothingDescribesATopologyFor_IsRefusedWhileTheRunIsPlanned()
    {
        // The default used to be a file this package never shipped, found missing only once SQL Server had started.
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<TestDefaultServiceBusDefinition>();
        ServiceBusSendTrigger trigger = new("bus", new ServiceBusMessage("payload"));

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(
            () => environment.ResolveComponents([], ((IHasEnvironmentRequirements)trigger).GetEnvironmentRequirements(null!)));

        Assert.Contains("uses Service Bus ('bus')", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("ConfigureServiceBusTopology", refusal.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ServiceBusConfigLocator_NamesEveryCandidateWhenNothingMatches()
    {
        // Climbing to the drive root used to let a coincidentally named file outside the repository win
        // in silence; a miss now says exactly where it looked.
        Exception exception = Assert.Throws<System.Reflection.TargetInvocationException>(
            () => InvokeServiceBusConfigLocator(Path.Combine("Configurations", "ServiceBus", "definitely-absent.json")));

        FrameworkConfigurationException configurationException = Assert.IsType<FrameworkConfigurationException>(exception.InnerException);
        Assert.Contains("definitely-absent.json", configurationException.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("repository boundary", configurationException.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ServiceBusConfigLocator_RejectsAnAbsolutePathThatDoesNotExist()
    {
        string absent = Path.Combine(Path.GetTempPath(), $"tf-absent-{Guid.NewGuid():N}.json");

        Exception exception = Assert.Throws<System.Reflection.TargetInvocationException>(
            () => InvokeServiceBusConfigLocator(absent));

        Assert.IsType<FrameworkConfigurationException>(exception.InnerException);
    }

    private static string InvokeServiceBusConfigLocator(string relativePath)
        => typeof(DockerAzureEnvironment).Assembly
            .GetType("TestFramework.Container.Azure.ServiceBusConfigLocator")!
            .GetMethod("Resolve", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, [relativePath, null])!
            .ToString()!;

    [Fact]
    public void ResolveComponents_ThrowsWhenFunctionAppRegistrationIsMissing()
    {
        DockerAzureEnvironment environment = new();
        var functionStep = new IsLiveTriggers().FunctionApp("func");

        FrameworkConfigurationException exception = Assert.Throws<FrameworkConfigurationException>(() => environment.ResolveComponents([], ((IHasEnvironmentRequirements)functionStep).GetEnvironmentRequirements(null!)));

        Assert.Contains("func", exception.Message);
    }

    [Fact]
    public void ALogicAppRequirement_IsNotThisEnvironmentsToServe_SoALiveLogicAppCanRunBesideContainers()
    {
        // Damage before: any Logic App requirement threw, so a run could not use a live Logic App at all once
        // this environment provided its storage.
        DockerAzureEnvironment environment = new();
        var logicAppStep = new IsLiveTriggers().LogicApp("logic");

        Assert.False(environment.ProvidesEveryResourceOf(AzureResourceKinds.LogicApp));
        Assert.Empty(environment.ResolveComponents([], ((IHasEnvironmentRequirements)logicAppStep).GetEnvironmentRequirements(null!)));
    }

    [Fact]
    public void ResolveComponents_ThrowsWhenCosmosArtifactsDisagreeOnPartitionKeyPath()
    {
        DockerAzureEnvironment environment = new();
        ArtifactInstanceGeneric[] artifacts =
        [
            CreateArtifactInstance<CosmosDbItemArtifactDescriber<TestCosmosItem>, CosmosDbItemArtifactData<TestCosmosItem>, CosmosDbItemArtifactReference<TestCosmosItem>>(
                new CosmosDbItemArtifactDescriber<TestCosmosItem>(),
                "first",
                AzureExt.Artifact.DB.CosmosDbRef<TestCosmosItem>("cosmos", Var.Const("id-1"), Var.Const(new Microsoft.Azure.Cosmos.PartitionKey("tenant-1"))),
                new CosmosDbItemArtifactData<TestCosmosItem>(new TestCosmosItem("id-1", "tenant-1"))),
            CreateArtifactInstance<CosmosDbItemArtifactDescriber<TestCosmosItemAlternatePartition>, CosmosDbItemArtifactData<TestCosmosItemAlternatePartition>, CosmosDbItemArtifactReference<TestCosmosItemAlternatePartition>>(
                new CosmosDbItemArtifactDescriber<TestCosmosItemAlternatePartition>(),
                "second",
                AzureExt.Artifact.DB.CosmosDbRef<TestCosmosItemAlternatePartition>("cosmos", Var.Const("id-2"), Var.Const(new Microsoft.Azure.Cosmos.PartitionKey("tenant-2"))),
                new CosmosDbItemArtifactData<TestCosmosItemAlternatePartition>(new TestCosmosItemAlternatePartition("id-2", "tenant-2")))
        ];

        FrameworkConfigurationException exception = Assert.Throws<FrameworkConfigurationException>(() => environment.ResolveComponents(artifacts, []));

        Assert.Contains("conflicting partition key paths", exception.Message);
    }

    /// <summary>
    /// A storage account this run needs and nothing describes is refused before a container starts.
    /// </summary>
    /// <remarks>
    /// The message changed with the rule it enforces. It used to name a configuration store and tell the
    /// caller to register one; a run answers for its own configuration now, so that advice pointed at a
    /// channel reaching nothing and following it exactly would have changed nothing. Renamed as well as
    /// rewritten, because a case called "without config store" is a case that will drift back.
    /// </remarks>
    [Fact]
    public async Task AStorageAccountNothingDescribesIsRefusedBeforeAnythingStarts()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<TestStorageDefinition>();
        var blobStep = new IsLiveTriggers().Blob("storage");

        environment.ResolveComponents([], ((IHasEnvironmentRequirements)blobStep).GetEnvironmentRequirements(null!));

        object component = Activator.CreateInstance(typeof(DockerAzureEnvironment).Assembly.GetType("TestFramework.Container.Azure.Components.AzuriteEnvComponent")!, true)!;
        Task createTask = (Task)component.GetType().GetMethod("CreateAsync")!.Invoke(component,
        [environment, RunContext.Detached(new ServiceCollection().BuildServiceProvider())])!;

        FrameworkConfigurationException exception = await Assert.ThrowsAsync<FrameworkConfigurationException>(async () => await createTask);
        Assert.Contains("nothing in this run supplies it", exception.Message, StringComparison.Ordinal);
        Assert.Contains("azure.storageaccount/'storage'", exception.Message, StringComparison.Ordinal);

        // Both ways out, because from here they are the same answer.
        Assert.Contains("Add the configuration entry", exception.ToString(), StringComparison.Ordinal);
        Assert.Contains("give the definition", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveComponents_IncludeAppliesInfrastructureOverrides()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<TestDefaultServiceBusDefinition>()
            .Include<TestInfrastructureDefinition>();
        ServiceBusSendTrigger trigger = new("bus", new ServiceBusMessage("payload"));

        IReadOnlyCollection<EnvComponentIdentifier> result = environment.ResolveComponents([], ((IHasEnvironmentRequirements)trigger).GetEnvironmentRequirements(null!));

        Assert.Contains(DockerAzureEnvironment.ServiceBusComponentId, result);
        Assert.Equal("custom/azurite:1", typeof(DockerAzureEnvironment).GetMethod("GetAzuriteImage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(environment, []));
        Assert.Equal("custom/cosmos:1", typeof(DockerAzureEnvironment).GetMethod("GetCosmosDbImage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(environment, []));
        Assert.Equal("custom/mssql:1", typeof(DockerAzureEnvironment).GetMethod("GetMsSqlImage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(environment, []));
        Assert.Equal(1024, typeof(DockerAzureEnvironment).GetMethod("GetMsSqlMemoryLimitMb", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(environment, []));
        Assert.Equal("custom/servicebus:1", typeof(DockerAzureEnvironment).GetMethod("GetServiceBusImage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(environment, []));
        Assert.Equal("StrongerPassword_123!", typeof(DockerAzureEnvironment).GetProperty("PinnedMsSqlPassword", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(environment));
        Assert.Equal(Path.Combine("Infrastructure", "bus-topology.json"), typeof(DockerAzureEnvironment).GetMethod("GetServiceBusTopologyConfigPath", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(environment, []));
    }

    [Fact]
    public void Include_ThrowsWhenInfrastructureOverridesConflict()
    {
        FrameworkConfigurationException exception = Assert.Throws<FrameworkConfigurationException>(() => DockerAzureEnvironment.For<TestInfrastructureDefinition>()
            .Include<ConflictingInfrastructureDefinition>());

        Assert.Contains(nameof(DockerAzureInfrastructureDefinition.AzuriteImage), exception.Message);
    }

    [Fact]
    public void Include_ThrowsWhenInfrastructureTopologyConflictsWithCustomServiceBusTopology()
    {
        FrameworkConfigurationException exception = Assert.Throws<FrameworkConfigurationException>(() => DockerAzureEnvironment.For<TestInfrastructureDefinition>()
            .Include<ConflictingTopologyServiceBusDefinition>());

        Assert.Contains("a topology config file cannot be combined", exception.Message);
    }

    [Fact]
    public void ResolveComponents_RefusesAQueueTheFluentTopologyDoesNotDeclare_NamingTheDefinition()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<MisnamedQueueServiceBusDefinition>();
        ServiceBusSendTrigger trigger = new("bus", new ServiceBusMessage("payload"));

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => environment.ResolveComponents([], ((IHasEnvironmentRequirements)trigger).GetEnvironmentRequirements(null!)));

        Assert.Contains(nameof(MisnamedQueueServiceBusDefinition), refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("queue 'ordrs'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveComponents_RefusesASubscriptionTheFluentTopologyDoesNotDeclare()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<MisnamedSubscriptionServiceBusDefinition>();
        ServiceBusSendTrigger trigger = new("bus", new ServiceBusMessage("payload"));

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => environment.ResolveComponents([], ((IHasEnvironmentRequirements)trigger).GetEnvironmentRequirements(null!)));

        Assert.Contains("subscription 'missing' of topic 'fluent-topic'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveComponents_UnitesTheFluentTopologiesOfTwoDefinitions()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<FluentServiceBusDefinition>()
            .Include<SecondFluentServiceBusDefinition>();
        ServiceBusSendTrigger trigger = new("bus", new ServiceBusMessage("payload"));

        environment.ResolveComponents([], ((IHasEnvironmentRequirements)trigger).GetEnvironmentRequirements(null!));

        object source = typeof(DockerAzureEnvironment).GetMethod("GetServiceBusTopologySource", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(environment, [])!;
        string json = ServiceBusTopologySerializer.Serialize(((ServiceBusTopologySource)source).Topology!);
        Assert.Contains("fluent-topic", json, StringComparison.Ordinal);
        Assert.Contains("second-queue", json, StringComparison.Ordinal);
    }

    [Fact]
    public void AFunctionAppSetting_NamingAContainerTheStorageDefinitionDoesNotDeclare_IsRefused()
    {
        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => DockerAzureEnvironment.For<UndeclaredContainerFunctionAppDefinition>());

        Assert.Contains("'mpas'", refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("maps", refusal.AvailableOptions);
    }

    [Fact]
    public void AFunctionAppSetting_NamingADeclaredContainer_ReachesTheApp()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<DeclaredContainerFunctionAppDefinition>();

        Dictionary<string, string> settings = BuildFunctionAppSettings(environment, "func", new Dictionary<string, string?>
        {
            ["StorageAccount:declaring:ConnectionString"] = AzuriteConnectionString,
            ["StorageAccount:declaring:BlobContainerName"] = "default-container",
            ["StorageAccount:declaring:TableName"] = "defaulttable",
        });

        Assert.Equal("maps", settings["MapsContainerName"]);
    }

    [Fact]
    public void TwoStorageBindingsNamingDifferentContainersUnderOneAppSetting_AreRefused()
    {
        DockerFunctionAppBuilder builder = new DockerFunctionAppBuilder()
            .UseStorageAccount<DeclaringStorageDefinition>(new FunctionAppStorageAccountBinding
            {
                BlobContainerSettings = new Dictionary<string, string> { ["ContainerName"] = "maps" },
            });

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => builder
            .UseStorageAccount<DeclaringStorageDefinition>(new FunctionAppStorageAccountBinding
            {
                BlobContainerSettings = new Dictionary<string, string> { ["ContainerName"] = "default-container" },
            }));

        Assert.Contains("'ContainerName'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAppSettingABindingWrites_CannotAlsoBeSetByHand()
    {
        DockerFunctionAppBuilder builder = new DockerFunctionAppBuilder().UseStorageAccount<TestStorageDefinition>();

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => builder.WithAppSetting("azurewebjobsstorage", "UseDevelopmentStorage=true"));

        Assert.Contains("'azurewebjobsstorage'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAppSettingSetByHand_CannotAlsoBeWrittenByABinding()
    {
        DockerFunctionAppBuilder builder = new DockerFunctionAppBuilder().WithAppSetting("StorageAccountConnectionString", "UseDevelopmentStorage=true");

        Assert.Throws<FrameworkConfigurationException>(() => builder.UseStorageAccount<TestStorageDefinition>());
    }

    [Fact]
    public void TwoDefinitionsThatEachCreateTheSchemaOfOneDatabase_AreRefused_WhateverTheCaseOfItsName()
    {
        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() =>
            DockerAzureEnvironment.For<OrdersSchemaDefinition>().Include<BillingSchemaDefinition>());

        Assert.Contains(nameof(OrdersSchemaDefinition), refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains(nameof(BillingSchemaDefinition), refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ACosmosDefinitionThatSaysNeitherPartitionKeyNorDocumentType_IsRefused()
    {
        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => DockerAzureEnvironment.For<KeylessCosmosDefinition>());

        Assert.Contains("'keyless-cosmos'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AServiceBusEntityNamedOnlyInConfiguration_ThatTheTopologyDoesNotDeclare_IsRefusedBeforeTheEmulatorStarts()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<FluentServiceBusDefinition>();
        ServiceBusSendTrigger trigger = new("bus", new ServiceBusMessage("payload"));
        environment.ResolveComponents([], ((IHasEnvironmentRequirements)trigger).GetEnvironmentRequirements(null!));

        using ServiceProvider services = ConfigInstance.Create()
            .LoadAzureConfig()
            .OverrideConfig(new Dictionary<string, string?>
            {
                ["ServiceBus:bus:ConnectionString"] = "Endpoint=sb://localhost/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=key=;",
                ["ServiceBus:bus:QueueName"] = "fluent-topc",
            })
            .BuildServiceProvider();

        FrameworkConfigurationException refusal = await Assert.ThrowsAsync<FrameworkConfigurationException>(() =>
            environment.GetComponent(DockerAzureEnvironment.ServiceBusComponentId).CreateAsync(environment, RunContext.Detached(services)));

        Assert.Contains("queue 'fluent-topc'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    private const string AzuriteConnectionString = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=key=;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1;QueueEndpoint=http://127.0.0.1:10001/devstoreaccount1;TableEndpoint=http://127.0.0.1:10002/devstoreaccount1;";

    // Declared as configuration, like the case above: the definitions' own declarations carry placeholder addresses,
    // which a real run publishes over.
    private static Dictionary<string, string> BuildFunctionAppSettings(DockerAzureEnvironment environment, string identifier, Dictionary<string, string?> configuration)
    {
        using ServiceProvider services = ConfigInstance.Create()
            .LoadAzureConfig()
            .OverrideConfig(configuration)
            .BuildServiceProvider();

        return (Dictionary<string, string>)typeof(DockerAzureEnvironment).Assembly
            .GetType("TestFramework.Container.Azure.Components.FunctionAppEnvComponent")!
            .GetMethod("BuildAppSettings", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [environment, RunContext.Detached(services), environment.GetRequiredFunctionAppDescriptor(new FunctionAppIdentifier(identifier)), null])!;
    }

    [Fact]
    public void AStorageDefinition_DeclaresItsDefaultContainerAndTable_AndWhatItConfigures()
    {
        (IReadOnlyCollection<string> containers, IReadOnlyCollection<string> tables) = new DeclaringStorageDefinition().DeclaredStructure();

        Assert.Equal(["default-container", "maps"], containers);
        Assert.Equal(["audit", "defaulttable"], tables);
    }

    [Fact]
    public void ASqlDefinitionThatNamesNoDatabase_IsServedOnlyWhenARunUsesIt()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<UnnamedSqlDefinition>().Include<NamedSqlDefinition>();

        IReadOnlyCollection<string> served = (IReadOnlyCollection<string>)typeof(DockerAzureEnvironment).GetProperty("ServedSqlDatabaseIdentifiers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(environment)!;

        Assert.Equal(["named-sql"], served);
    }

    [Fact]
    public void ResolveComponents_MaterializesFluentServiceBusTopology()
    {
        DockerAzureEnvironment environment = DockerAzureEnvironment.For<FluentServiceBusDefinition>();
        ServiceBusSendTrigger trigger = new("bus", new ServiceBusMessage("payload"));

        IReadOnlyCollection<EnvComponentIdentifier> result = environment.ResolveComponents([], ((IHasEnvironmentRequirements)trigger).GetEnvironmentRequirements(null!));

        Assert.Contains(DockerAzureEnvironment.ServiceBusComponentId, result);

        object topologySource = typeof(DockerAzureEnvironment).GetMethod("GetServiceBusTopologySource", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(environment, [])!;
        object materialized = typeof(DockerAzureEnvironment).Assembly
            .GetType("TestFramework.Container.Azure.ServiceBusTopologyMaterializer")!
            .GetMethod("Materialize", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [topologySource, null])!;

        string configPath = (string)materialized.GetType().GetProperty("ConfigPath")!.GetValue(materialized)!;
        bool isTemporary = (bool)materialized.GetType().GetProperty("IsTemporary")!.GetValue(materialized)!;

        try
        {
            string json = File.ReadAllText(configPath);
            Assert.Contains("fluent-topic", json, StringComparison.Ordinal);
            Assert.Contains("fluent-subscription", json, StringComparison.Ordinal);
        }
        finally
        {
            if (isTemporary && File.Exists(configPath))
                File.Delete(configPath);
        }
    }

    private static void InvokeEnsureAzurite(string connectionString)
        => typeof(DockerAzureEnvironment).Assembly
            .GetType("TestFramework.Container.Azure.ConnectionStringGuards")!
            .GetMethod("EnsureAzurite", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, [connectionString]);

    private static void InvokeEnsureServiceBus(string connectionString)
        => typeof(DockerAzureEnvironment).Assembly
            .GetType("TestFramework.Container.Azure.ConnectionStringGuards")!
            .GetMethod("EnsureServiceBus", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, [connectionString]);

    private static void InvokeEnsureCosmos(string connectionString)
        => typeof(DockerAzureEnvironment).Assembly
            .GetType("TestFramework.Container.Azure.ConnectionStringGuards")!
            .GetMethod("EnsureCosmos", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, [connectionString]);

    private static void InvokeEnsureSql(string connectionString)
        => typeof(DockerAzureEnvironment).Assembly
            .GetType("TestFramework.Container.Azure.ConnectionStringGuards")!
            .GetMethod("EnsureSql", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, [connectionString]);

    private sealed class TestRow;

    private sealed class TestStorageDefinition : DockerStorageAccountDefinition
    {
        public override StorageAccountIdentifier Identifier => "storage";
    }

    private sealed class TestCosmosDefinition : DockerCosmosDbDefinition<TestCosmosItem>
    {
        public override CosmosDbIdentifier Identifier => "cosmos";
    }

    private sealed class DefaultedCosmosDefinition : DockerCosmosDbDefinition<TestCosmosItem>
    {
        public override CosmosDbIdentifier Identifier => "cosmos-default";

            protected override string? DatabaseName => "test-db";
            protected override string? ContainerName => "test-container";
    }

    private sealed class TestServiceBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "bus";

        public override string TopologyConfigPath => Path.Combine("TestTopology", "servicebus.json");

        public DockerServiceBusEndpoint Trigger
            => DockerServiceBusEndpoint.TopicSubscription("processing-topic", "processing-subscription");

        public DockerServiceBusEndpoint Reply
            => DockerServiceBusEndpoint.TopicSubscription("processing-topic", "processing-subscription");
    }

    private sealed class TestDefaultServiceBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "bus";
    }

    private sealed class FluentServiceBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "bus";

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
        {
            builder.AddNamespace("sbemulatorns", ns => ns
                .AddTopic("fluent-topic", topic => topic.AddSubscription("fluent-subscription")));
        }
    }

    private sealed class DeclaringStorageDefinition : DockerStorageAccountDefinition
    {
        public override StorageAccountIdentifier Identifier => "declaring";

        protected override string? BlobContainerName => "default-container";

        protected override string? TableName => "defaulttable";

        protected override void ConfigureStorage(DockerStorageAccountBuilder storage)
            => storage.BlobContainer("maps").BlobContainer("maps").Table("audit");
    }

    private sealed class UndeclaredContainerFunctionAppDefinition : DockerFunctionAppDefinition
    {
        public override FunctionAppIdentifier Identifier => "func";

        public override ContainerSource Source => ContainerSource.Directory(AppContext.BaseDirectory);

        protected override void Configure(DockerFunctionAppBuilder builder)
            => builder.UseStorageAccount<DeclaringStorageDefinition>(new FunctionAppStorageAccountBinding
            {
                BlobContainerSettings = new Dictionary<string, string> { ["MapsContainerName"] = "mpas" },
            });
    }

    private sealed class DeclaredContainerFunctionAppDefinition : DockerFunctionAppDefinition
    {
        public override FunctionAppIdentifier Identifier => "func";

        public override ContainerSource Source => ContainerSource.Directory(AppContext.BaseDirectory);

        protected override void Configure(DockerFunctionAppBuilder builder)
            => builder.UseStorageAccount<DeclaringStorageDefinition>(new FunctionAppStorageAccountBinding
            {
                BlobContainerSettings = new Dictionary<string, string> { ["MapsContainerName"] = "maps" },
            });
    }

    private sealed class OrdersSchemaDefinition : DockerSqlDatabaseDefinition<SchemaContext>
    {
        public override SqlDatabaseIdentifier Identifier => "orders-sql";

        protected override string? DatabaseName => "orders";

        protected override SchemaContext CreateContext(Microsoft.EntityFrameworkCore.DbContextOptions<SchemaContext> options) => new(options);
    }

    private sealed class BillingSchemaDefinition : DockerSqlDatabaseDefinition<SchemaContext>
    {
        public override SqlDatabaseIdentifier Identifier => "billing-sql";

        protected override string? DatabaseName => "Orders";

        protected override SchemaContext CreateContext(Microsoft.EntityFrameworkCore.DbContextOptions<SchemaContext> options) => new(options);
    }

    private sealed class SchemaContext(Microsoft.EntityFrameworkCore.DbContextOptions<SchemaContext> options) : Microsoft.EntityFrameworkCore.DbContext(options);

    private sealed class KeylessCosmosDefinition : DockerCosmosDbDefinition
    {
        public override CosmosDbIdentifier Identifier => "keyless-cosmos";

        protected override string? DatabaseName => "keyless-db";

        protected override string? ContainerName => "keyless-items";
    }

    private sealed class UnnamedSqlDefinition : DockerSqlDatabaseDefinition
    {
        public override SqlDatabaseIdentifier Identifier => "unnamed-sql";
    }

    private sealed class NamedSqlDefinition : DockerSqlDatabaseDefinition
    {
        public override SqlDatabaseIdentifier Identifier => "named-sql";

        protected override string? DatabaseName => "named";
    }

    private sealed class MisnamedQueueServiceBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "bus";

        protected override ServiceBusConfig? CreateDefaultConfig() => BuildConfig("", DockerServiceBusEndpoint.Queue("ordrs"));

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
            => builder.AddNamespace("sbemulatorns", ns => ns.AddQueue("orders"));
    }

    private sealed class MisnamedSubscriptionServiceBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "bus";

        protected override ServiceBusConfig? CreateDefaultConfig() => BuildConfig("", DockerServiceBusEndpoint.TopicSubscription("fluent-topic", "missing"));

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
            => builder.AddNamespace("sbemulatorns", ns => ns.AddTopic("fluent-topic", topic => topic.AddSubscription("fluent-subscription")));
    }

    private sealed class SecondFluentServiceBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "second-bus";

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
            => builder.AddNamespace("sbemulatorns", ns => ns.AddQueue("second-queue"));
    }

    private sealed class TestFunctionHost;

    private sealed class MinimalFunctionAppDefinition : DockerFunctionAppDefinition
    {
        public override FunctionAppIdentifier Identifier => "func";

        // Never started: the source only has to be declarable, and a directory that exists is.
        public override ContainerSource Source => ContainerSource.Directory(AppContext.BaseDirectory);
    }

    private sealed class TestFunctionAppDefinition : DockerFunctionAppDefinition
    {
        public override FunctionAppIdentifier Identifier => "func";

        // Never started: the source only has to be declarable, and a directory that exists is.
        public override ContainerSource Source => ContainerSource.Directory(AppContext.BaseDirectory);

        protected override void Configure(DockerFunctionAppBuilder builder)
        {
            builder
                .UseStorageAccount<TestStorageDefinition>()
                .UseCosmosDb<TestCosmosDefinition>()
                .UseServiceBusTrigger<TestServiceBusDefinition>(d => d.Trigger)
                .UseServiceBusReply<TestServiceBusDefinition>(d => d.Reply)
                .UseSqlDatabase<TestSqlDatabaseDefinition>();
        }
    }

    private sealed class TestSqlDatabaseDefinition : DockerSqlDatabaseDefinition
    {
        public override SqlDatabaseIdentifier Identifier => "sql";

        protected override string? DatabaseName => "orders";
    }

    private sealed class ContractLoggingFunctionAppDefinition : DockerFunctionAppDefinition
    {
        public override FunctionAppIdentifier Identifier => "func-contract";

        // Never started: the source only has to be declarable, and a directory that exists is.
        public override ContainerSource Source => ContainerSource.Directory(AppContext.BaseDirectory);

        protected override void ConfigureDependencies(DockerAzureDependencyBuilder dependencies)
        {
            dependencies.Include<ContractLoggingServiceBusDefinition>();
        }

        protected override void ConfigureContracts(DockerAzureContractBuilder contracts)
        {
            contracts.Require(new ServiceBusEndpointContract
            {
                ContractKey = "reply",
                ServiceBusIdentifier = "bus",
                EndpointKind = ServiceBusEndpointKind.TopicSubscription,
                EntityName = "processing-topic",
                SubscriptionName = "processing-subscription",
            });
        }
    }

    private sealed class ContractLoggingServiceBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "bus";

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
            => builder.AddNamespace("sbemulatorns", ns => ns.AddTopic("processing-topic", topic => topic.AddSubscription("processing-subscription")));

        protected override void ConfigureContracts(DockerAzureContractBuilder contracts)
        {
            contracts.Provide(new ServiceBusEndpointContract
            {
                ContractKey = "reply",
                ServiceBusIdentifier = Identifier,
                EndpointKind = ServiceBusEndpointKind.TopicSubscription,
                EntityName = "processing-topic",
                SubscriptionName = "processing-subscription",
            });
        }
    }

    private sealed class SynthesizedFunctionAppDefinition : DockerFunctionAppDefinition
    {
        public override FunctionAppIdentifier Identifier => "auto-func";

        // Never started: the source only has to be declarable, and a directory that exists is.
        public override ContainerSource Source => ContainerSource.Directory(AppContext.BaseDirectory);
    }

    private sealed class TestInfrastructureDefinition : DockerAzureInfrastructureDefinition
    {
        public override string? AzuriteImage => "custom/azurite:1";
        public override string? CosmosDbImage => "custom/cosmos:1";
        public override string? MsSqlImage => "custom/mssql:1";
        public override int? MsSqlMemoryLimitMb => 1024;
        public override string? ServiceBusImage => "custom/servicebus:1";
        public override string? MsSqlPassword => "StrongerPassword_123!";
        public override string? ServiceBusTopologyConfigPath => Path.Combine("Infrastructure", "bus-topology.json");
    }

    private sealed class ConflictingInfrastructureDefinition : DockerAzureInfrastructureDefinition
    {
        public override string? AzuriteImage => "custom/azurite:2";
    }

    private sealed class ConflictingTopologyServiceBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "bus";

        public override string TopologyConfigPath => Path.Combine("Conflicting", "bus-topology.json");
    }

    private sealed record TestCosmosItem(
        [property: JsonProperty("id")] string Id,
        [property: JsonProperty("PartitionKey")] string PartitionKey);

    private sealed record TestCosmosItemAlternatePartition(
        [property: JsonProperty("id")] string Id,
        [property: JsonProperty("TenantId")] string PartitionKey);

    private sealed class TestTableEntity : global::Azure.Data.Tables.ITableEntity
    {
        public string PartitionKey { get; set; } = "pk";
        public string RowKey { get; set; } = "rk";
        public DateTimeOffset? Timestamp { get; set; }
        public global::Azure.ETag ETag { get; set; }
    }

    /// <summary>
    /// An artifact to hand an environment, made the way anything makes one.
    /// </summary>
    /// <remarks>
    /// This used to reflect over the artifact instance's internal constructor, and broke the moment that
    /// constructor gained a parameter. <c>ArtifactStore.Add</c> is the public way now - the store is the
    /// only thing that may hold an artifact, so it is also the thing that makes one.
    /// </remarks>
    /// <summary>A reference from some other package, shaped like an Azure one by accident.</summary>
    private sealed class ForeignReference : ArtifactReference<ForeignReference, ForeignDescriber, ForeignData>
    {
        public StorageAccountIdentifier Identifier => "storage";

        public SqlDatabaseIdentifier DbIdentifier => "sql";

        public override Task<ArtifactResolveResult<ForeignDescriber, ForeignData, ForeignReference>> ResolveToDataAsync(RunContext context, ArtifactVersionIdentifier versionIdentifier)
            => Task.FromResult(new ArtifactResolveResult<ForeignDescriber, ForeignData, ForeignReference> { Found = false });

        public override void DeclareIO(TestFramework.Core.Steps.Options.StepIOContract contract)
        {
        }

        public override void OnPinReference(RunContext context)
        {
        }

        public override string ToString() => nameof(ForeignReference);
    }

    private sealed class ForeignDescriber : ArtifactDescriber<ForeignDescriber, ForeignData, ForeignReference>
    {
        public override Task Setup(RunContext context, ForeignData data, ForeignReference reference) => Task.CompletedTask;

        public override Task Deconstruct(RunContext context, ForeignReference reference) => Task.CompletedTask;

        public override string ToString() => nameof(ForeignDescriber);
    }

    private sealed class ForeignData : ArtifactData<ForeignData, ForeignDescriber, ForeignReference>
    {
        public override string ToString() => nameof(ForeignData);
    }

    private static ArtifactInstanceGeneric CreateArtifactInstance<TArtifactDescriber, TArtifactData, TArtifactReference>(
        TArtifactDescriber describer,
        ArtifactIdentifier identifier,
        TArtifactReference reference,
        TArtifactData data)
        where TArtifactDescriber : ArtifactDescriber<TArtifactDescriber, TArtifactData, TArtifactReference>, new()
        where TArtifactData : ArtifactData<TArtifactData, TArtifactDescriber, TArtifactReference>
        where TArtifactReference : ArtifactReference<TArtifactReference, TArtifactDescriber, TArtifactData>
        => RunContext.Detached().Artifacts.Add<TArtifactDescriber, TArtifactData, TArtifactReference>(identifier, reference, data);

    private static void AssertInnerInvalidOperation(Action action)
    {
        TargetInvocationException exception = Assert.Throws<TargetInvocationException>(action);
        Assert.IsType<FrameworkConfigurationException>(exception.InnerException);
    }

    private static ScopedLogger CreateLogger(IRunDebugger debugger)
    {
        Type debuggingRunSessionType = typeof(VariableStore).Assembly.GetType("TestFramework.Core.Debugger.DebuggingRunSession", throwOnError: true)!;
        object debuggingSession = Activator.CreateInstance(
            debuggingRunSessionType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            // Caller-info arguments passed explicitly: reflection does not fill in defaults.
            args: [debugger, null, 0],
            culture: null)!;

        return (ScopedLogger)typeof(ScopedLogger)
            .GetMethod("CreateWithDebuggerSession", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [debuggingSession])!;
    }

    private sealed class RecordingRunDebugger : IRunDebugger
    {
        private readonly object logGate = new();
        private readonly List<DebugLogEntry> logEntries = [];

        public IReadOnlyList<DebugLogEntry> LogEntries
        {
            get { lock (logGate) { return [.. logEntries]; } }
        }

        /// <summary>
        /// Waits until a log entry matching <paramref name="predicate"/> has been delivered.
        /// </summary>
        /// <remarks>
        /// The run session queues log entries and drains them on a single consumer, so asserting
        /// immediately after the code under test races that delivery.
        /// </remarks>
        public async Task<bool> WaitForLogAsync(Func<DebugLogEntry, bool> predicate, TimeSpan? timeout = null)
        {
            DateTime deadline = DateTime.UtcNow.Add(timeout ?? TimeSpan.FromSeconds(5));
            while (true)
            {
                if (LogEntries.Any(predicate))
                    return true;

                if (DateTime.UtcNow >= deadline)
                    return false;

                await Task.Delay(15).ConfigureAwait(false);
            }
        }

        public Task SignalInitTimelineRunAsync(string sessionId, DebugRunStart start) => Task.CompletedTask;
        public Task SignalEntityTransitionAsync(string sessionId, DebugEntityTransition transition) => Task.CompletedTask;
        public Task SignalValueUpdateAsync(string sessionId, DebugValueUpdate update) => Task.CompletedTask;
        public Task SignalLogEntryAsync(string sessionId, DebugLogEntry entry)
        {
            // Written from the session's drain thread, read from the test thread.
            lock (logGate) { logEntries.Add(entry); }
            return Task.CompletedTask;
        }
        public Task SignalAssertionAsync(string sessionId, DebugAssertionEntry entry) => Task.CompletedTask;
        public Task SignalTimelineRunFinishedAsync(string sessionId, DebugRunJudgement judgement) => Task.CompletedTask;
        public Task SignalAndWaitBreakpointHitAsync(string sessionId, string stage, int stepId) => Task.CompletedTask;
    }
}