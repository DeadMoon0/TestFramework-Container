using Azure.Data.Tables;
using Azure.Messaging.ServiceBus;
using Microsoft.Azure.Cosmos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TestFramework.Azure;
using TestFramework.Azure.Configuration;
using TestFramework.Azure.Configuration.SpecificConfigs;
using TestFramework.Azure.DB.SqlDatabase;
using TestFramework.Azure.Extensions;
using TestFramework.Azure.Identifier;
using TestFramework.Azure.ServiceBus;
using TestFramework.Azure.StorageAccount.Blob;
using TestFramework.Azure.StorageAccount.Table;
using TestFramework.Config;
using TestFramework.Container.Azure;
using TestFramework.Container.Azure.FunctionApp;
using TestFramework.Container.Sources;
using TestFramework.Container.Azure.ServiceBusFunctionApp;
using TestFramework.Config.Builder.InstanceBuilder;
using TestFramework.Core.Environment;
using TestFramework.Core.Exceptions;
using TestFramework.Core.Steps;
using TestFramework.Core.Steps.Options;
using TestFramework.Core.Timelines;
using TestFramework.Core.Timelines.Builder.TimelineBuilder;
using TestFramework.Core.Timelines.Builder.TimelineRunBuilder;
using TestFramework.Core.Variables;
using System.Net;
using System.Net.Http;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
namespace TestFramework.Container.Azure.Tests;

[Collection(DockerAzureSmokeCollectionDefinition.CollectionName)]
public class DockerAzureEnvironmentSmokeTests
{
    internal const string SmokeTableName = "smoketable";

    private readonly DockerAzureSmokeCollectionFixture _fixture;

    public DockerAzureEnvironmentSmokeTests(DockerAzureSmokeCollectionFixture fixture)
    {
        _fixture = fixture;
    }

    internal sealed class SmokeStorageDefinition : DockerStorageAccountDefinition
    {
        public override StorageAccountIdentifier Identifier => "storage";
    }

    internal sealed class SmokeCosmosDefinition : DockerCosmosDbDefinition<SmokeTableEntity>
    {
        public override CosmosDbIdentifier Identifier => "cosmos";
    }

    internal sealed class SmokeFunctionServiceBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "func-bus";

        public DockerServiceBusEndpoint Trigger
            => DockerServiceBusEndpoint.TopicSubscription("smoke-trigger-topic", "smoke-trigger-subscription");

        public DockerServiceBusEndpoint Reply
            => DockerServiceBusEndpoint.TopicSubscription("smoke-reply-topic", "smoke-reply-default");

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
            => ConfigureDedicatedFunctionAppServiceBusTopology(builder);
    }

    internal sealed class SmokeServiceBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "bus";

        public DockerServiceBusEndpoint Reply
            => DockerServiceBusEndpoint.TopicSubscription("default-topic", "default-subscription");
        }

    internal sealed class SmokeFunctionTriggerBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "func-trigger-bus";

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
            => ConfigureDedicatedFunctionAppServiceBusTopology(builder);
    }

    internal sealed class SmokeFunctionReplyBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "func-reply-bus";

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
            => ConfigureDedicatedFunctionAppServiceBusTopology(builder);
    }

    internal sealed class SmokeFunctionAppDefinition : DockerFunctionAppDefinition
    {
        public override FunctionAppIdentifier Identifier => "func";

        // Published on the host, because the payload is mounted into the Functions host image.
        public override ContainerSource Source =>
            ContainerSource.Project("../TestFramework.Container.Azure.FunctionApp/TestFramework.Container.Azure.FunctionApp.csproj")
                .BuiltOnHost();

        protected override void Configure(DockerFunctionAppBuilder builder)
        {
            builder
                .UseStorageAccount<SmokeStorageDefinition>(new FunctionAppStorageAccountBinding { TableNameSettingName = "StorageTableName" })
                .UseCosmosDb<SmokeCosmosDefinition>()
                .UseServiceBusReply<SmokeServiceBusDefinition>(d => d.Reply)

                // The app's own settings beside the bindings, onto resources only the map names.
                .UseAppConfig<AppConfigFunctionAppTests.OrdersAppMap>(AppConfigFunctionAppTests.OrdersAppSettings);
        }
    }

    internal sealed class SmokeServiceBusFunctionAppDefinition : DockerFunctionAppDefinition
    {
        public override FunctionAppIdentifier Identifier => "func-sb";

        public override ContainerSource Source =>
            ContainerSource.Project("../TestFramework.Container.Azure.ServiceBusFunctionApp/TestFramework.Container.Azure.ServiceBusFunctionApp.csproj")
                .BuiltOnHost();

        protected override void Configure(DockerFunctionAppBuilder builder)
        {
            builder
                .UseStorageAccount<SmokeStorageDefinition>()
                .UseServiceBusTrigger<SmokeFunctionServiceBusDefinition>(d => d.Trigger)
                .UseServiceBusReply<SmokeFunctionServiceBusDefinition>(d => d.Reply);
        }
    }

    /// <summary>
    /// One topic, two subscriptions filtered on an application property - declared by three definitions alike, which
    /// the environment unites with everything else in the namespace.
    /// </summary>
    private static void ConfigureFilteredTopology(DockerServiceBusTopologyBuilder builder)
    {
        builder.AddNamespace("sbemulatorns", ns => ns
            .AddTopic("smoke-filtered", topic => topic
                .AddSubscription("channel-a", subscription => subscription.MaxDeliveryCount(3).SqlFilter("only-a", "channel = 'a'"))
                .AddSubscription("channel-b", subscription => subscription.MaxDeliveryCount(3).SqlFilter("only-b", "channel = 'b'"))));
    }

    internal sealed class SmokeFilterSendBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "filter-send";

        protected override ServiceBusConfig? CreateDefaultConfig() => BuildConfig("", DockerServiceBusEndpoint.Topic("smoke-filtered"));

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder) => ConfigureFilteredTopology(builder);
    }

    internal sealed class SmokeFilterABusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "filter-a";

        protected override ServiceBusConfig? CreateDefaultConfig() => BuildConfig("", DockerServiceBusEndpoint.TopicSubscription("smoke-filtered", "channel-a"));

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder) => ConfigureFilteredTopology(builder);
    }

    internal sealed class SmokeFilterBBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "filter-b";

        protected override ServiceBusConfig? CreateDefaultConfig() => BuildConfig("", DockerServiceBusEndpoint.TopicSubscription("smoke-filtered", "channel-b"));

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder) => ConfigureFilteredTopology(builder);
    }

    private static void ConfigureDedicatedFunctionAppServiceBusTopology(DockerServiceBusTopologyBuilder builder)
    {
        // run-override-queue is the queue a run-local configuration override switches 'bus' to; a name the topology
        // does not declare is refused before the run starts.
        builder.AddNamespace("sbemulatorns", ns => ns
            .AddQueue("default-queue")
            .AddQueue("run-override-queue")
            .AddTopic("default-topic", topic => topic.AddSubscription("default-subscription"))
            .AddTopic("smoke-trigger-topic", topic => topic.AddSubscription("smoke-trigger-subscription"))
            .AddTopic("smoke-reply-topic", topic => topic.AddSubscription("smoke-reply-default")));
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task Timeline_CanRunBlobIsLiveWithDockerAzureEnvironment_WhenSmokeEnabled()
    {
        await RunSmokeTimelineAsync(
            [builder => builder.SetupArtifact("blob").WithRetry(5, CalcDelays.Fixed(TimeSpan.FromSeconds(2))).Trigger(AzureExt.Trigger.IsLive.Blob("storage", AlivenessLevel.Resource))],
            runBuilder => runBuilder.AddArtifact("blob", new StorageAccountBlobArtifactReference("storage", Var.Const("smoke-blob.txt")), new StorageAccountBlobArtifactData([1, 2, 3], new Dictionary<string, string>())), assertions: run => Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.AzuriteComponentId)));
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task Timeline_CanRunTableIsLiveWithDockerAzureEnvironment_WhenSmokeEnabled()
    {
        await RunSmokeTimelineAsync(
            [builder => builder.SetupArtifact("table").Trigger(AzureExt.Trigger.IsLive.Table("storage", AlivenessLevel.Resource)).WithTimeout(TimeSpan.FromMinutes(1))],
            runBuilder => runBuilder.AddArtifact(
                "table",
                    new StorageAccountTableEntityArtifactReference<SmokeTableEntity>("storage", Var.Const(SmokeTableName), Var.Const("pk"), Var.Const("rk")),
                new StorageAccountTableEntityArtifactData<SmokeTableEntity>(new SmokeTableEntity())), assertions: run => Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.AzuriteComponentId)));
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task Timeline_CanRunCosmosIsLiveWithDockerAzureEnvironment_WhenSmokeEnabled()
    {
        await RunSmokeTimelineAsync(
            [builder => builder.Trigger(AzureExt.Trigger.IsLive.CosmosDb("cosmos", AlivenessLevel.Authenticated)).WithTimeout(TimeSpan.FromMinutes(2))], assertions: run => Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.CosmosDbComponentId)));
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task Timeline_CanRunSqlIsLiveWithDockerAzureEnvironment_WhenSmokeEnabled()
    {
        await RunSmokeTimelineAsync(
            [builder => builder.Trigger(AzureExt.Trigger.IsLive.SqlDatabase("sql"))], assertions: run => Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.MsSqlComponentId)));
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task Timeline_CanRunServiceBusStepsWithDockerAzureEnvironment_WhenSmokeEnabled()
    {
        await RunSmokeTimelineAsync(
            [builder => builder.Trigger(AzureExt.Trigger.ServiceBus.Send("bus", new ServiceBusMessage("payload")))], assertions: run =>
            {
                Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.ServiceBusComponentId));
                Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.MsSqlComponentId));
            });
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task AMessage_ReachesOnlyTheSubscriptionWhoseSqlFilterMatchesIt()
    {
        ServiceBusMessage message = new("payload") { ApplicationProperties = { ["channel"] = "a" } };
        Timeline timeline = Timeline.Create()
            .Trigger(AzureExt.Trigger.ServiceBus.Send("filter-send", message))
            .WaitForEvent(AzureExt.Event.ServiceBus.MessageReceived("filter-a")).WithTimeout(TimeSpan.FromMinutes(1))
            .WaitForNoEvent(AzureExt.Event.ServiceBus.MessageReceived("filter-b"), TimeSpan.FromSeconds(5))
            .Build();

        // On the shared environment, whose persistent requirements do not name these three: the emulator was started
        // for other identifiers, and still has to serve every one the environment declares.
        await timeline.SetupRun().SetEnv(_fixture.GetEnv()).RunAsync();
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task AnIdentifierNamedOnlyInConfiguration_OnAnEmulatorAnEarlierRunStarted_IsRefusedBeforeAnyStep()
    {
        // Warm the shared emulators first, so this run reuses them rather than starting its own.
        await RunSmokeTimelineAsync([builder => builder.Trigger(AzureExt.Trigger.ServiceBus.Send("bus", new ServiceBusMessage("warm")))]);

        Timeline timeline = Timeline.Create()
            .Trigger(AzureExt.Trigger.ServiceBus.Send("config-only", new ServiceBusMessage("payload")))
            .Build();

        TimelineRunFailedException failure = await Assert.ThrowsAsync<TimelineRunFailedException>(() => timeline.SetupRun().SetEnv(_fixture.GetEnv(builder => builder
            .OverrideConfig("ServiceBus:config-only:ConnectionString", "Endpoint=sb://localhost/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=local")
            .OverrideConfig("ServiceBus:config-only:QueueName", "default-queue"))).RunAsync());
        Assert.Contains("never published an address for it", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task Timeline_CanRunAllAzureStepsAcrossDockerAzureComponents_WhenSmokeEnabled()
    {
        await RunSmokeTimelineAsync(
            [
                builder => builder.SetupArtifact("blob").WithRetry(5, CalcDelays.Fixed(TimeSpan.FromSeconds(2))).Trigger(AzureExt.Trigger.IsLive.Blob("storage", AlivenessLevel.Resource)),
                builder => builder.SetupArtifact("table").Trigger(AzureExt.Trigger.IsLive.Table("storage", AlivenessLevel.Resource)).WithTimeout(TimeSpan.FromMinutes(1)),
                builder => builder.Trigger(AzureExt.Trigger.IsLive.CosmosDb("cosmos", AlivenessLevel.Authenticated)).WithTimeout(TimeSpan.FromMinutes(2)),
                builder => builder.Trigger(AzureExt.Trigger.IsLive.SqlDatabase("sql")),
                builder => builder.Trigger(AzureExt.Trigger.ServiceBus.Send("bus", new ServiceBusMessage("payload")))
            ],
            runBuilder => runBuilder
                .AddArtifact("blob", new StorageAccountBlobArtifactReference("storage", Var.Const("smoke-blob.txt")), new StorageAccountBlobArtifactData([1, 2, 3], new Dictionary<string, string>()))
                    .AddArtifact("table", new StorageAccountTableEntityArtifactReference<SmokeTableEntity>("storage", Var.Const(SmokeTableName), Var.Const("pk"), Var.Const("rk")), new StorageAccountTableEntityArtifactData<SmokeTableEntity>(new SmokeTableEntity())), assertions: run =>
                    {
                        Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.AzuriteComponentId));
                        Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.CosmosDbComponentId));
                        Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.MsSqlComponentId));
                        Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.ServiceBusComponentId));
                    });
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task Timeline_CanReachDockerHostedFunctionAppHost_WithoutExternalDependencies()
    {
        Timeline timeline = Timeline.Create()
            .Trigger(AzureExt.Trigger.IsLive.FunctionApp("func", AlivenessLevel.Reachable))
            .WithTimeout(TimeSpan.FromMinutes(1))
            .Label("function-live")
            .Build();

        await timeline.SetupRun().SetEnv(_fixture.GetEnv()).RunAsync(run =>
        {
            Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.FunctionAppComponentId));
        });
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task Timeline_CallsAFunctionLevelEndpoint_WithTheKeysTheContainerStartedWith()
    {
        // Before the container was given keys, the host generated its own and every call above anonymous got 401.
        Timeline timeline = Timeline.Create()
            .Trigger(AzureExt.Trigger.FunctionApp.Http("func").SelectFunction("KeyedHttp", HttpMethod.Post).Call())
                .GetStatusCode("status")
                .WithTimeout(TimeSpan.FromMinutes(1))
            .Build();

        await timeline.SetupRun().SetEnv(_fixture.GetEnv()).RunAsync(run =>
        {
            run.Variable<HttpStatusCode>("status").Should().Be(HttpStatusCode.OK);
        });
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task Timeline_ReusesPersistentInfrastructureAcrossMultipleRuns()
    {
        TimelineRun? firstRun = null;
        await RunSmokeTimelineAsync(
            [builder => builder.SetupArtifact("blob").WithRetry(5, CalcDelays.Fixed(TimeSpan.FromSeconds(2))).Trigger(AzureExt.Trigger.IsLive.Blob("storage", AlivenessLevel.Resource))],
            runBuilder => runBuilder.AddArtifact("blob", new StorageAccountBlobArtifactReference("storage", Var.Const("reuse-first.txt")), new StorageAccountBlobArtifactData([1, 2, 3], new Dictionary<string, string>())),
            assertions: run => firstRun = run);

        await RunSmokeTimelineAsync(
            [builder => builder.SetupArtifact("blob").WithRetry(5, CalcDelays.Fixed(TimeSpan.FromSeconds(2))).Trigger(AzureExt.Trigger.IsLive.Blob("storage", AlivenessLevel.Resource))],
            runBuilder => runBuilder.AddArtifact("blob", new StorageAccountBlobArtifactReference("storage", Var.Const("reuse-second.txt")), new StorageAccountBlobArtifactData([1, 2, 3], new Dictionary<string, string>())),
            assertions: secondRun =>
            {
                Assert.Same(
                    firstRun!.EnvironmentContext.GetState<object>(DockerAzureEnvironment.NetworkComponentId),
                    secondRun.EnvironmentContext.GetState<object>(DockerAzureEnvironment.NetworkComponentId));
                Assert.Same(
                    firstRun.EnvironmentContext.GetState<object>(DockerAzureEnvironment.AzuriteComponentId),
                    secondRun.EnvironmentContext.GetState<object>(DockerAzureEnvironment.AzuriteComponentId));
            });
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task Timeline_UsesRunLocalServiceBusConfigOverrides_OnTopOfPersistentSnapshot()
    {
        Timeline timeline = Timeline.Create()
            .Trigger(new InspectServiceBusConfigStep()).Label("inspect-servicebus-config")
            .Build();

        // One key, overriding one entry of the persistent slice's declaration. The rest of the entry - and every
        // address the running containers published over it - is inherited, which is what the old store
        // registration could not express: a store replaced the whole entry or nothing.
        await timeline.SetupRun().SetEnv(_fixture.GetEnv(builder =>
            builder.OverrideConfig("ServiceBus:bus:QueueName", "run-override-queue"))).RunAsync(run =>
            {
                Assert.Equal("run-override-queue", Assert.IsType<InspectServiceBusConfigResult>(run.Step("inspect-servicebus-config").LastResult.Result).QueueName);
                Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.ServiceBusComponentId));
            });
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task Timeline_CanInvokeDockerHostedFunctionAppServiceBusTrigger_WithDedicatedServiceBusHost()
    {
        const string correlationId = "smoke-servicebus-correlation";

        Timeline timeline = Timeline.Create()
            .Trigger(AzureExt.Trigger.IsLive.FunctionApp("func-sb", AlivenessLevel.Reachable)).WithTimeout(TimeSpan.FromMinutes(1)).Label("func-sb-reachable")
            .Trigger(AzureExt.Trigger.ServiceBus.Send("func-trigger-bus", Var.Const(new ServiceBusMessage(correlationId) { CorrelationId = correlationId })))
            .WaitForEvent(AzureExt.Event.ServiceBus.MessageReceived("func-reply-bus").WithCorrelationId(Var.Const(correlationId)).CompleteMessage(Var.Const(true))).WithTimeout(TimeSpan.FromMinutes(1)).Label("reply-received")
            .Build();

        await timeline.SetupRun().SetEnv(_fixture.GetEnv()).RunAsync(run =>
        {
            ServiceBusReceivedMessageContext result = Assert.IsType<ServiceBusReceivedMessageContext>(run.Step("reply-received").LastResult.Result);
            Assert.Equal(correlationId, result.Message.CorrelationId);
            Assert.Equal("servicebus-smoke-processed", result.Message.Subject);
            Assert.Equal($"processed:{correlationId}", result.Message.Body.ToString());
            Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.FunctionAppComponentId));
            Assert.True(run.EnvironmentContext.Contains(DockerAzureEnvironment.ServiceBusComponentId));
        });
    }

    private async Task RunSmokeTimelineAsync(
        IReadOnlyList<Func<ITimelineBuilder, ITimelineBuilder>> configureSteps,
        Func<ITimelineRunBuilder, ITimelineRunBuilder>? configureRunBuilder = null,
        Action<IConfigInstanceBuilder>? configureConfig = null,
        Action<TimelineRun>? assertions = null)
    {
        ITimelineBuilder builder = Timeline.Create();
        foreach (Func<ITimelineBuilder, ITimelineBuilder> configureStep in configureSteps)
            builder = configureStep(builder);

        Timeline timeline = builder.Build();
        ITimelineRunBuilder runBuilder = timeline.SetupRun().SetEnv(_fixture.GetEnv(configureConfig));
        if (configureRunBuilder is not null)
            runBuilder = configureRunBuilder(runBuilder);

        await runBuilder.RunAsync(run =>
        {
            assertions?.Invoke(run);
        });
    }

    internal sealed class SmokeSqlDbContext(DbContextOptions<SmokeSqlDbContext> options) : DbContext(options);

    internal sealed class SmokeTableEntity : ITableEntity
    {
        public string PartitionKey { get; set; } = "pk";
        public string RowKey { get; set; } = "rk";
        public DateTimeOffset? Timestamp { get; set; }
        public global::Azure.ETag ETag { get; set; }
    }

    private sealed class InspectServiceBusConfigStep : TestFramework.Core.Steps.Step<InspectServiceBusConfigResult>, IHasEnvironmentRequirements
    {
        public override string Name => "inspect-servicebus-config";

        public override string Description => "Reads the active Service Bus config for the current run.";

        public override bool DoesReturn => true;

        public IReadOnlyCollection<EnvironmentRequirement> GetEnvironmentRequirements(VariableStore variableStore)
            => [new(AzureResourceKinds.ServiceBus, "bus")];

        public override Task<InspectServiceBusConfigResult?> Execute(RunContext context)
        {
            ServiceBusConfig config = context.Configured<ServiceBusConfig>("bus");
            return Task.FromResult<InspectServiceBusConfigResult?>(new(config.QueueName ?? throw new InvalidOperationException("Service Bus queue name was not configured.")));
        }

        public override TestFramework.Core.Steps.Step<InspectServiceBusConfigResult> Clone() => new InspectServiceBusConfigStep().WithClonedOptions(this);

        public override void DeclareIO(TestFramework.Core.Steps.Options.StepIOContract contract)
        {
        }

        public override TestFramework.Core.Steps.StepInstance<TestFramework.Core.Steps.Step<InspectServiceBusConfigResult>, InspectServiceBusConfigResult> GetInstance()
            => new(this);
    }

    private sealed record InspectServiceBusConfigResult(string QueueName) : StepResultContext;
}