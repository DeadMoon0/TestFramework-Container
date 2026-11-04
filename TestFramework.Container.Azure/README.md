# TestFramework.Container.Azure

`TestFramework.Container.Azure` lets a normal TestFramework Azure timeline run against Docker-backed emulator infrastructure.

Use it when you want to keep the normal `TestFramework.Azure` timeline shape, but you want Blob, Table, Cosmos, SQL Server, or Service Bus dependencies to come from local containers instead of a live Azure environment.

**Important limitation:** Logic Apps are not supported in container mode. A run can still drive a live Azure-hosted Logic App beside the containerised resources: this environment does not stand in for Logic Apps, so their requirements go to the live configuration.

## Pick The Smallest Starting Point

Choose the entry path that matches how much infrastructure shape you already know.

1. Existing Azure timeline, explicit component graph: use `DockerAzureEnvironment.For<TRootDefinition>()`.
2. One local Function App plus common bindings: use the additive helpers `ForFunctionApp(identifier, source)`, `ForFunctionAppWithStorage<TStorage>(...)`, `ForFunctionAppWithStorageAndCosmos<...>(...)`, `ForFunctionAppWithStorageAndServiceBus<...>(...)` or `ForFunctionAppWithCommonBindings<...>(...)`.
3. Live Azure resources or Logic Apps: stay on the `TestFramework.Azure` path; Docker/bootstrap is intentionally a Container concern.

## Install

```bash
dotnet add package TestFramework.Container.Azure
```

## What It Adds

The package plugs into the run through `SetEnv(...)` with a `DockerAzureEnvironment`.

That environment:
- starts the required emulator components before the main timeline steps run
- publishes each container's mapped endpoint on the run, where steps read it with `context.Configured<T>(identifier)`
- validates the resolved component graph and binds compatible contracts before startup
- keeps the normal identifier-driven Azure config contract intact

The placeholder config can still be registered explicitly by the test project, but definition classes can also own that registration when a shared test stack wants each component to describe its own shape. Those placeholders act as logical identifiers; the runtime endpoints come from the activated component graph.

The timeline itself still looks like a normal TestFramework timeline. The environment is the switch that makes the run container-backed.

Logic Apps are not supported in the Docker container package. Keep Logic App tests on the live Azure-hosted path instead.

## Prerequisites

- Docker Desktop or another compatible Docker engine must be running
- every identifier the timeline uses needs its names - which blob container, which database - from a configuration entry or from its definition (`BlobContainerName`, `DatabaseName` and the like); the addresses come from the containers
- Service Bus scenarios need a valid topology, preferably through `ConfigureServiceBusTopology(...)`
- configuration is loaded with `LoadDockerAzureConfig()`, which also points the Cosmos client at the emulator and accepts its development certificate

## Migrate An Existing Azure Timeline

If you already have a timeline that runs against real Azure, the migration path is intentionally small:

1. Keep the timeline itself unchanged.
2. Keep the same Azure identifier names in your configuration.
3. Give each identifier its names, in configuration or on its definition; the containers publish the addresses.
4. Load configuration with `LoadDockerAzureConfig()` in place of `LoadAzureConfig()`.
5. Switch the run builder to `SetEnv(DockerAzureEnvironment.For<TRootDefinition>())`.

In the normal case, the only runtime change is the `SetEnv(...)` call plus the definition class that describes the emulator-backed component graph.

Cosmos is why step 4 matters: the emulator serves a development certificate, and `LoadDockerAzureConfig()` is what accepts it. A run that loads plain `LoadAzureConfig()` fails at its first Cosmos call.

## Quick Function App Fast Path

When you do not need a reusable multi-component graph yet, start with the helper that matches the bindings your Function App actually uses.

<!-- snippet: fast-path -->
```csharp
await timeline
    .SetupRun(config)
    .SetEnv(DockerAzureEnvironment.ForFunctionAppWithStorageAndServiceBus<MainStorage, SharedMessaging>(
        "Default",
        ContainerSource.Project("../Processor/Processor.csproj").BuiltOnHost(),
        bus => bus.Incoming,
        bus => bus.Reply))
    .RunAsync();
```

Use the full definition model when you need shared stacks, explicit contracts, or reusable composition across many tests. Use the helper entrypoints when you just need a working local Function App path first.

## Golden Sample

<!-- snippet: golden-sample -->
```csharp
using TestFramework.Azure;
using TestFramework.Azure.Extensions;
using TestFramework.Azure.Identifier;
using TestFramework.Config;
using TestFramework.Container.Azure;
using TestFramework.Core.Timelines;
using Xunit;

public class ContainerAzureSample
{
    private sealed class OrdersStorage : DockerStorageAccountDefinition
    {
        public override StorageAccountIdentifier Identifier => "orders";

        // The definition names its blob container, so the run needs no configuration entry for it.
        protected override string? BlobContainerName => "incoming";
    }

    [Fact]
    public async Task Timeline_runs_against_an_emulated_storage_account()
    {
        Timeline timeline = Timeline.Create()
            .Trigger(AzureExt.Trigger.IsLive.Blob("orders", AlivenessLevel.Authenticated))
            .Build();

        await timeline
            .SetupRun(ConfigInstance.Create().LoadDockerAzureConfig().Build())
            .SetEnv(DockerAzureEnvironment.For<OrdersStorage>())
            .RunAsync(run =>
            {
                Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.AzuriteComponentId));
            });
    }
}
```

Why this is the default shape:
- the timeline stays consumer-first and looks like a normal Azure test
- the definition names its blob container, so the run needs no configuration entry; Azurite starts in seconds
- `SetEnv(DockerAzureEnvironment.For<...>())` makes the root component explicit, while dependent components stay with the component type that needs them
- assertions focus on the run result and the created environment components

## Definition-Based Composition

Use named definition classes when you want the infrastructure shape to be visible in code and easy to share between test projects.
Each class should describe one component. When a component needs other components, declare those dependencies through component types.
If a shared test stack needs fixed placeholder config, let that component class own the registration for its own identifier instead of scattering detached config objects elsewhere.

The current public model is single-source-of-truth based:
- each definition owns exactly one realized identity
- dependencies are explicit graph edges
- contracts describe compatible reuse between providers and consumers
- Function App definitions own their resource bindings
- `Include<TDefinition>()` makes a definition available, but does not mark it as used on its own

<!-- snippet: composition -->
```csharp
public sealed class MainStorage : DockerStorageAccountDefinition
{
    public override StorageAccountIdentifier Identifier => "MainStorage";

    protected override string? BlobContainerName => "uploads";
}

public sealed class MainDb : DockerCosmosDbDefinition<SampleDocument>
{
    public override CosmosDbIdentifier Identifier => "MainDb";

    protected override string? DatabaseName => "AppDb";

    protected override string? ContainerName => "Documents";
}

public sealed class ProcessingReply : DockerServiceBusDefinition
{
    public override ServiceBusIdentifier Identifier => "ProcessingReply";

    public DockerServiceBusEndpoint Reply
        => DockerServiceBusEndpoint.TopicSubscription("processing-reply", "Default");

    protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
    {
        builder.AddNamespace("sbemulatorns", ns => ns
            .AddTopic("processing-reply", topic => topic.AddSubscription("Default")));
    }
}

public sealed class DefaultFunctionApp : DockerFunctionAppDefinition
{
    public override FunctionAppIdentifier Identifier => "Default";

    // The payload is mounted into the Functions host, so a project source publishes on the host.
    public override ContainerSource Source =>
        ContainerSource.Project("../AnalysisProcessor/AnalysisProcessor.csproj").BuiltOnHost();

    protected override void Configure(DockerFunctionAppBuilder builder)
    {
        builder
            .UseStorageAccount<MainStorage>()
            .UseCosmosDb<MainDb>()
            .UseServiceBusReply<ProcessingReply>(bus => bus.Reply);
    }
}

await timeline
    .SetupRun(config)
    .SetEnv(DockerAzureEnvironment.For<DefaultFunctionApp>())
    .RunAsync();
```

In that example, including `DefaultFunctionApp` is enough because its `Configure(...)` method already declares `MainStorage`, `MainDb`, and `ProcessingReply` by component type.
The component types are the contract: identifier, dependency graph, and, when useful for a shared setup, the default names they own; the addresses are published by the containers when they start.

`.UseStorageAccount<TStorage>()` injects `StorageTableName` by default when the storage config defines `TableName`.
Pass a `FunctionAppStorageAccountBinding` when your Function App reads a different setting name, or set `TableNameSettingName` to `null` to inject none:

<!-- snippet: storage-binding -->
```csharp
builder.UseStorageAccount<OrdersStorage>(new FunctionAppStorageAccountBinding
{
    TableNameSettingName = "OrdersTable",
});
```

At runtime, the Function App definition is compiled into a descriptor that carries:
- launch metadata such as image and extra app settings
- dependency edges for graph validation and activation
- resource bindings used to derive the actual app settings inside the Function App container

A definition names its own resources - `BlobContainerName` and `TableName` on a
storage definition, `DatabaseName` and `ContainerName` on a Cosmos one - so a shared stack needs no configuration
entries for them. A configuration entry for the same identifier still wins: a default is for what nobody wrote down.

A Function App container starts with known keys - `Code` (the function key) and `AdminCode` (the master key) on
the definition, fixed per identifier unless overridden - and publishes them to the run under the same names. A function-level endpoint
therefore answers the run's calls, and a key in a configuration entry cannot drift from the one the host holds:
the published value takes precedence.

## The App's Own Settings

The `Use{Kind}` bindings name each setting by hand. An app that ships a settings file already says which settings
it has - `ServiceBus:Entities:OrdersOut:EntityPath`, `Storage:InvoiceContainer` - so the solution describes that
layout once, as an `AppConfigMap` (TestFramework.Core; the Azure patterns come from `AzureAppConfig` in
TestFramework.Azure), and the Function App is handed every key of the file from the environment:

<!-- snippet: app-config-map -->
```csharp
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
```

An app usually names many Service Bus entities, and one Service Bus identifier is one entity. A
`DockerServiceBusEntitiesDefinition` declares several identifiers at once, each served exactly like a
`DockerServiceBusDefinition` of its own - its queue, topic or subscription declared to the run, the emulator's
connection string published for the test and for the network - and each checked against the combined topology
while the run is planned:

<!-- snippet: app-config-entities -->
```csharp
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
```

<!-- snippet: app-config-use -->
```csharp
public sealed class OrdersFunctionApp : DockerFunctionAppDefinition
{
    public override FunctionAppIdentifier Identifier => "orders";

    public override ContainerSource Source => ContainerSource.Project("../Orders/Orders.csproj").BuiltOnHost();

    // The app's own settings file, read where the app keeps it; every key reaches the container from the environment.
    protected override void Configure(DockerFunctionAppBuilder builder)
        => builder.UseAppConfig<OrdersAppMap>(AppSettings.FromFile("../Orders/local.settings.json"));
}
```

A relative path is read from the current directory - the test's output folder - so link the application's settings
file into the test project with `CopyToOutputDirectory`, rather than pointing at its source location. `Keep` names the
settings it keeps: a placeholder may select an instance (`Bus:Entities:{entity}:ConnectionName`) but not the setting
itself, so a key the application adds under a kept section is refused rather than kept unchecked.

At container start every key is written as an app setting in its `__` form: resource values as a container on the
network reaches them, units by the name their storage definition declares, kept keys as the file has them, and
`http://unreachable.invalid/` for every key marked unreachable. The resources the map names are started before the app.

Refused, and when:

- a key the map does not account for, a key two patterns claim, a pattern that matches nothing - when the definition
  is included, so a setting the app adds later stops the run instead of reaching the container with its production value;
- a key the map writes that a `Use{Kind}` binding or `WithAppSetting` also writes (compared without regard to case,
  `:` and `__` alike), in whichever order they are declared, and a second `UseAppConfig` on one app;
- a resource no definition of the environment declares, a blob container or table the storage definition does not
  declare, a queue path routed to an identifier declared as a topic (or the reverse), and another app's address -
  while the run is planned, naming the map, the keys and the identifier.

A key the Functions host itself is started with, such as `FUNCTIONS_WORKER_RUNTIME`, keeps the host's value. For an
app without a settings file, the `Use{Kind}` bindings remain.

## Contracts And Explicit Reuse

Contracts are the preferred mechanism when a consumer should bind to one compatible provider rather than to "whatever happened to be included".

<!-- snippet: contracts -->
```csharp
public sealed class ReplyBus : DockerServiceBusDefinition
{
    public override ServiceBusIdentifier Identifier => "bus";

    protected override void ConfigureContracts(DockerAzureContractBuilder contracts)
    {
        contracts.Provide(new ServiceBusEndpointContract
        {
            ContractKey = "reply",
            ServiceBusIdentifier = Identifier,
            EndpointKind = ServiceBusEndpointKind.Queue,
            EntityName = "processing-reply",
        });
    }
}

public sealed class ReplyConsumerFunctionApp : DockerFunctionAppDefinition
{
    public override FunctionAppIdentifier Identifier => "func";

    public override ContainerSource Source =>
        ContainerSource.Project("../ReplyConsumer/ReplyConsumer.csproj").BuiltOnHost();

    protected override void ConfigureDependencies(DockerAzureDependencyBuilder dependencies)
    {
        dependencies.Include<ReplyBus>();
    }

    protected override void ConfigureContracts(DockerAzureContractBuilder contracts)
    {
        contracts.Require(new ServiceBusEndpointContract
        {
            ContractKey = "reply",
            ServiceBusIdentifier = "bus",
            EndpointKind = ServiceBusEndpointKind.Queue,
            EntityName = "processing-reply",
        });
    }
}
```

Contract binding happens before runtime startup, so ambiguous or missing providers fail during resolution instead of later during container startup.

## Declared Structure

Structure belongs to the environment, content to artifacts. Every blob container, table, Cosmos container and SQL
schema a definition declares is created when its emulator starts and again after every reset, before the first step
and with no artifact involved:

<!-- snippet: declared-structure -->
```csharp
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
```

- A container or table named in configuration (`BlobContainerName`, `TableName`) is created as well.
- A Cosmos definition needs its partition key: from its document type (`DockerCosmosDbDefinition<TDocument>`) or
  from `PartitionKeyPath`. A definition with neither is refused when it is included.
- A SQL definition with a context migrates the database (or creates it from the model when there are no migrations),
  and SQL row artifacts for it use the same context; no `AddSqlArtifactContexts` is needed. One database has one
  such definition: two contexts creating the schema of one database are refused, names compared without regard to
  case.
- Artifacts never create structure. Writing into a container nobody declared fails at that write, saying so.
- A Function App binds further declared containers and tables by app setting through
  `FunctionAppStorageAccountBinding.BlobContainerSettings` / `TableSettings`; a name the storage definition does not
  declare is refused when the Function App is defined. Every app setting has one writer: two bindings writing
  different values into one setting are refused, and so is `WithAppSetting` on a setting a binding writes.
- The reset deletes everything and re-creates what is declared. With `AzureResetMode.None` nothing is deleted, and
  the declared structure is still created on every run. Every emulator publishes its address for every declared
  identifier, so a run is never limited to the identifiers of the run that started the emulator.

## Service Bus Topology

The preferred pattern is to describe Service Bus emulator topology fluently on the definition that owns it:

<!-- snippet: topology -->
```csharp
public sealed class ProcessingReply : DockerServiceBusDefinition
{
    public override ServiceBusIdentifier Identifier => "ProcessingReply";

    protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
    {
        builder.AddNamespace("sbemulatorns", ns => ns
            .AddTopic("processing-reply", topic => topic.AddSubscription("Default")));
    }
}
```

Use this when you want the sample to stay self-contained and the topology to live next to the identifier and config it belongs to. If the topology is invalid, the Service Bus component still fails during environment startup before the main timeline steps run.

The fluent topology covers everything the emulator's config file can say: entity properties, SQL and correlation
filters with optional actions, and the emulator's logging. A setting left unset is not written, so the emulator keeps
its default:

<!-- snippet: topology-filters -->
```csharp
public sealed class ChannelOut : DockerServiceBusDefinition
{
    public override ServiceBusIdentifier Identifier => "channel-out";

    protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
    {
        builder.AddNamespace("sbemulatorns", ns => ns
            .AddQueue("errors", queue => queue.MaxDeliveryCount(3).LockDuration(TimeSpan.FromMinutes(1)))
            .AddTopic("channel-out", topic => topic
                .AddSubscription("mail", sub => sub.SqlFilter("mail-only", "channel = 'mail'"))
                .AddSubscription("tenant-a", sub => sub.CorrelationFilter("by-tenant", filter => filter.Property("tenant", "a")))));
    }
}
```

Each definition may declare the entities it uses; the environment unites them. An entity two definitions declare has
to be declared alike, and a queue, topic or subscription a definition or Function App binding names but no topology
declares is refused while the run is planned. A name that only the run's configuration gives is checked as soon as
the configuration is at hand: before the emulator starts, or before the first step on an emulator an earlier run
started.

Names follow the emulator's rules, which are checked as the topology is declared: a namespace, queue, topic or
subscription is declared once, a queue and a topic of one namespace never share a name, and names that differ only
in case are the same name. Logging is left to the emulator (the console) unless a definition calls `Logging(...)`;
two definitions asking for different logging are refused.

Function App bindings now select explicit endpoints from the Service Bus definition, for example:

<!-- snippet: endpoint-selection -->
```csharp
builder.UseServiceBusTrigger<SharedMessaging>(bus => bus.Incoming);
builder.UseServiceBusReply<SharedMessaging>(bus => bus.Reply);
```

This keeps one definition aligned with one namespace while still binding multiple queue/topic endpoints cleanly.

External JSON files are still supported through `TopologyConfigPath` or `ServiceBusTopologyConfigPath`, pointing at a file your test project copies to its output, but they are the escape hatch rather than the recommended style: a file is passed to the emulator as it is, cannot be combined with another source, and its entities are not checked against the definitions. There is no default: a run that uses Service Bus while no definition describes a topology is refused while it is planned, before any container starts.

## Troubleshooting Notes

- If a definition is included but no container starts for it, verify the timeline requirements or dependent definitions actually activate it.
- If graph validation fails, debug the definition graph first and the timeline second.
- If you are choosing between the local-only, Docker-backed, and live Azure paths, decide once per suite rather than per test, and decide on what the test needs to prove. A test about your own code's logic belongs on the local path, where nothing is started and a run costs milliseconds. A test about how your code behaves against a real storage account, Cosmos container, queue or SQL database belongs here, where the emulators behave like the service without the account. A test about configuration, identity or a service feature no emulator implements belongs on the live path with `TestFramework.Azure` against a real subscription. Mixing the three mental models inside one suite is what makes container tests feel slow and live tests feel flaky.

### Housekeeping

The first Docker work a run does also starts a detached sweep for what a killed test host left behind.
Ryuk reaps containers, networks and volumes and nothing else, so images this framework built, its
published output under `tf-*` in the temp directory, and the Service Bus topology files it generates
under `%TEMP%/TestFramework/servicebus-topologies` would otherwise stay forever. Anything of those older
than 24 hours goes.

Note that `docker image prune --filter until=` measures the image's creation time rather than its last
use, so an image built by a run that has already lasted more than a day is eligible while that run is
still going. Docker refuses to remove an image a running container came from, so the prune skips it.

Set `TESTFRAMEWORK_CONTAINER_NO_SWEEP` to turn housekeeping off. See the `TestFramework.Container`
README for the exact set of labels and names it touches.

### Queue, Topic, And Subscription Example

Use one fluent topology when a sample or shared stack needs multiple entities at once:

<!-- snippet: queue-topic-subscription -->
```csharp
public sealed class SharedMessaging : DockerServiceBusDefinition
{
    public override ServiceBusIdentifier Identifier => "messaging";

    public DockerServiceBusEndpoint Incoming => DockerServiceBusEndpoint.TopicSubscription("orders", "processor");

    public DockerServiceBusEndpoint Reply => DockerServiceBusEndpoint.TopicSubscription("orders-reply", "default");

    protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
    {
        builder.AddNamespace("sbemulatorns", ns => ns
            .AddQueue("audit-trail")
            .AddTopic("orders", topic => topic
                .AddSubscription("processor")
                .AddSubscription("dead-letter-review"))
            .AddTopic("orders-reply", topic => topic
                .AddSubscription("default")));
    }
}
```

Practical rule of thumb:
- use `AddQueue(...)` for queue-backed send/receive flows
- use `AddTopic(..., topic => topic.AddSubscription(...))` for pub/sub flows
- keep the topology next to the `DockerServiceBusDefinition` or `DockerAzureInfrastructureDefinition` that owns the related identifiers

## Typical Pattern

1. Give the identifiers your timeline uses their names, in configuration or on their definitions.
2. Load configuration with `LoadDockerAzureConfig()`.
3. Build the timeline the same way you would for a normal Azure test.
4. Add the root definition through `DockerAzureEnvironment.For<TRootDefinition>()` and chain `.Include<TDefinition>()` only when you need extra available definitions such as infrastructure overrides.
5. Let artifacts, environment requirements, dependency traversal, and contract bindings decide which concrete resources activate for the run.
6. Assert on `TimelineRun`, artifacts, and `EnvironmentContext` inside the `RunAsync(run => ...)` callback.

## Scaling Up A Test Suite

The beginner path above is optimized for one readable test.
When a suite grows and repeated container startup becomes the bottleneck, switch from per-run environment construction to a hosted environment that boots once and hands out fresh run environments.

The package already exposes that path through `DockerAzureHostedCollectionFixture<TState>`:

<!-- snippet: hosted-fixture -->
```csharp
using TestFramework.Azure;
using TestFramework.Azure.Extensions;
using TestFramework.Config;
using TestFramework.Container.Azure;
using TestFramework.Core.Environment;
using TestFramework.Core.Timelines;
using Xunit;

[CollectionDefinition(CollectionName, DisableParallelization = true)]
public sealed class DockerAzureHostedCollectionDefinition : ICollectionFixture<DockerAzureHostedFixture>
{
    public const string CollectionName = "DockerAzureHosted";
}

public sealed class DockerAzureHostedFixtureState : IDockerAzureHostedFixtureState
{
    public IReadOnlyList<EnvironmentRequirement> PersistentRequirements =>
    [
        new(AzureResourceKinds.StorageAccount, "MainStorage"),
        new(AzureResourceKinds.CosmosDb, "MainDb"),
        new(AzureResourceKinds.FunctionApp, "Default"),
    ];

    public DockerAzureEnvironment CreateEnvironment()
        => DockerAzureEnvironment
            .For<DefaultFunctionApp>()
            .Include<CustomInfrastructure>();

    public ConfigInstance CreatePersistentConfig()
        => ConfigInstance.Create().LoadDockerAzureConfig().Build();
}

// The base class does not implement IAsyncLifetime; you add it. That keeps xunit out of the package's
// runtime dependencies, and it is what lets a xunit v3 consumer write a ValueTask adapter instead.
public sealed class DockerAzureHostedFixture : DockerAzureHostedCollectionFixture<DockerAzureHostedFixtureState>, IAsyncLifetime;

[Collection(DockerAzureHostedCollectionDefinition.CollectionName)]
public sealed class HostedSuite(DockerAzureHostedFixture fixture)
{
    [Fact]
    public async Task Uses_a_fresh_run_environment_on_top_of_one_persistent_stack()
    {
        Timeline timeline = Timeline.Create()
            .Trigger(AzureExt.Trigger.IsLive.Blob("MainStorage", AlivenessLevel.Authenticated))
            .Build();

        await timeline
            .SetupRun()
            .SetEnv(fixture.GetEnv())
            .RunAsync();
    }
}
```

Note the `, IAsyncLifetime` on your own fixture. `DockerAzureHostedCollectionFixture<TState>` does not
implement it: this package is not a test project, and a public base class that implements
`Xunit.IAsyncLifetime` forces every consumer's runtime to supply that exact type. xunit v3 moved it to
`xunit.v3.core` with `ValueTask` returns, so a v3 consumer would meet a `TypeLoadException` rather than
a build error. `InitializeAsync` and `DisposeAsync` are still there with the v2 signatures and satisfy
the interface implicitly, and a v3 consumer can now write the adapter that the hard binding used to make
impossible:

<!-- snippet: xunit-v3-adapter -->
```csharp
public sealed class DockerAzureHostedFixture : DockerAzureHostedCollectionFixture<DockerAzureHostedFixtureState>, IAsyncLifetime
{
    ValueTask IAsyncLifetime.InitializeAsync() => new(InitializeAsync());
    ValueTask IAsyncDisposable.DisposeAsync() => new(DisposeAsync());
}
```

`TState` describes the complete environment shape and the configuration snapshot used for the hosted stack.
Only the components selected by `PersistentRequirements` are realized once up front.
Each later `GetEnv(...)` call still creates a fresh run environment and may add run-local config on top of the persistent snapshot.

Use this path when:
- smoke tests share the same environment shape across many test methods or classes
- container startup dominates test runtime
- you want one project-level helper that centralizes Docker Azure policy instead of rebuilding it in each test

Keep the per-run `SetEnv(DockerAzureEnvironment.For<...>())` shape for simple tests and examples.
Move to `DockerAzureHostedCollectionFixture<TState>` only when suite scale or runtime cost justifies it.

### What A Hosted Run Inherits

The containers survive the run, and so does everything written into them. A blob, a table row, a Cosmos
item, a storage queue message and a Service Bus message put there by one run are all still there when the
next run of the collection starts. The persistent components are not created a second time, so nothing
they do at startup happens again either.

The environment therefore purges the resources it declared before each run touches them. That is
`AzureResetMode.PurgeDeclaredResources`, the default:

| Resource | What the purge does |
| --- | --- |
| Storage | Deletes every blob container and table on the account, and clears every storage queue. The declared containers and tables are created again. |
| Cosmos | Deletes the declared container and creates it again with the recorded partition key. Far cheaper than deleting items one by one. |
| Service Bus | Drains the declared queue or topic subscription, dead-letter sub-queue included, with a receive-and-delete receiver. The topology itself is untouched: the emulator reads it from the config file it started with. |
| SQL | Drops and recreates only the databases named by declared `SqlDatabaseConfig`s. System databases and the Service Bus emulator's own database are never touched — dropping that one ends the emulator mid-suite. |

Only declared resources are in scope, and only a run that was handed already-running containers pays for
the purge: a run that started its own emulators skips it, because they came up empty seconds earlier.

One caveat is worth knowing before you rely on the default. Recreating a Cosmos container is cheap
against real Cosmos and heavy against the Linux emulator, and on a machine short of memory the emulator
has been observed to go away during it — the purge then fails the run with the endpoint it was talking
to. If you see that, either give Docker more memory or turn the reset off for that suite.

Turn it off with `UseResetMode` when a suite deliberately builds state across runs, or when the Cosmos
purge is too heavy for the machine:

<!-- snippet: no-reset -->
```csharp
public DockerAzureEnvironment CreateEnvironment()
    => DockerAzureEnvironment
        .For<DefaultFunctionApp>()
        .UseResetMode(AzureResetMode.None);
```

`None` keeps content, not missing structure: every declared container, table, Cosmos container and SQL schema is
still created before each run, so a run never depends on what an earlier run created or deleted.

Keep `DisableParallelization = true` on the collection definition, as the example above has it. Two runs
of one hosted collection share the same containers, so a parallel run would purge the data another run is
in the middle of asserting on.

## Infrastructure Overrides

Use an infrastructure definition when you need explicit emulator-level overrides.

Two of these earn an override on their own. `MsSqlImage` and `AzuriteImage` are pinned to a concrete
version by default, but `CosmosDbImage` and `ServiceBusImage` are not: the Linux Cosmos emulator ships
only moving tags, and the Service Bus emulator publishes no semantic version tag at all — Microsoft's
own compose templates use `latest` for it. A pull can therefore change either emulator between runs
with nothing in the repository to show for it. Pin them here, by tag or by digest, when a run has to be
reproducible over time.

`MsSqlPassword` is the only one you can safely leave alone: without it each SQL Server container generates
its own password, and ports are published on `127.0.0.1` when the daemon is local, so nothing on
the network can reach the running server. Override it only when something outside the run has to log
in with a password you already know.

<!-- snippet: infrastructure -->
```csharp
public sealed class CustomInfrastructure : DockerAzureInfrastructureDefinition
{
    public override string? AzuriteImage => "mcr.microsoft.com/azure-storage/azurite:3.35.0";
    public override string? CosmosDbImage => "mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-preview";
    public override string? MsSqlImage => "mcr.microsoft.com/mssql/server:2022-CU14-ubuntu-22.04";
    public override string? ServiceBusImage => "mcr.microsoft.com/azure-messaging/servicebus-emulator:latest";
    public override string? MsSqlPassword => "Your_Own_Password1!";

    protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
    {
        builder.AddNamespace("sbemulatorns", ns => ns
            .AddQueue("processing-input")
            .AddTopic("processing-reply", topic => topic.AddSubscription("Default")));
    }
}

await timeline
    .SetupRun(config)
    .SetEnv(DockerAzureEnvironment.For<DefaultFunctionApp>().Include<CustomInfrastructure>())
    .RunAsync();
```

Typical cases:
- provide a fluent Service Bus topology override at infrastructure scope
- pin emulator images for a shared test stack
- override SQL credentials for a local test environment

You can still keep using a JSON file when you want an external emulator config, but all new samples should prefer the fluent builder:

<!-- snippet: orders-bus -->
```csharp
public sealed class OrdersBus : DockerServiceBusDefinition
{
    public override ServiceBusIdentifier Identifier => "orders-bus";

    protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
    {
        builder.AddNamespace("sbemulatorns", ns => ns
            .AddTopic("orders", topic => topic.AddSubscription("processor"))
            .AddTopic("orders-reply", topic => topic.AddSubscription("default")));
    }
}
```

## Smoke Tests

The end-to-end smoke path runs as part of the normal Container Azure test project and no longer relies on an external opt-in flag:

```powershell
dotnet test .\UnitTests\TestFramework.Container.Azure.Tests\TestFramework.Container.Azure.Tests.csproj -c Release
```

## Related Packages

- `TestFramework.Azure` for Azure triggers, waits, and artifact types
- `TestFramework.Config` for building the service provider and reading configuration in a run
- `TestFramework.Core` for the base timeline model and run assertions

## Further Reading

- [Architecture](./Documentation/Architecture.md) for the single-source-of-truth component model, activation semantics, and Function App runtime binding design