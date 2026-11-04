using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using TestFramework.Config;
using TestFramework.Container.Sources;
using TestFramework.Container.Web.SampleApi;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Timelines;
using TestFramework.Core.Timelines.Assertions;
using TestFramework.Core.Variables;
using TestFramework.Web;
using TestFramework.Web.Extensions;
using TestFramework.Web.Identifier;
using TestFramework.Web.Sql;
using TestFramework.Web.Trigger.IsLive;
using Xunit;
using Order = TestFramework.Container.Web.Tests.ApiContainerSmokeTests.Order;

namespace TestFramework.Container.Web.Tests;

/// <summary>
/// An application whose settings reach it only through its app config map works against the containers: it writes
/// to the database the map routed its connection string to.
/// </summary>
/// <remarks>Needs a Docker daemon. Run with <c>--filter "Category=DockerSmoke"</c>.</remarks>
[Trait("Category", "DockerSmoke")]
public class AppConfigApiSmokeTests
{
    /// <summary>The sample application's settings as it would ship them, every address a production one.</summary>
    private static AppSettings SampleApiSettings => AppSettings.FromJson("""
        {
          "ConnectionStrings": { "Sales": "Server=sales-prod.example.com;Database=Sales;Integrated Security=true" },
          "Pricing": { "BaseUrl": "https://pricing.example.com/" },
          "Features": { "FastCheckout": "true" }
        }
        """, "sample api appsettings.json");

    private sealed class SampleApiMap : AppConfigMap
    {
        protected override void Map(AppConfigMapBuilder map) => map
            .Value("ConnectionStrings:Sales", _ => AppConfigTarget.Of(WebResourceKinds.SqlKind, ValueNames.ConnectionString, "mapped-sales"))
            .Unreachable("Pricing:BaseUrl")
            .Keep("Features:FastCheckout");
    }

    private sealed class MappedSalesSqlDefinition : DockerSqlDefinition
    {
        public override SqlIdentifier Identifier => "mapped-sales";

        protected override void Configure(DockerSqlBuilder builder) => builder
            .WithDatabase("MappedSalesDb")
            .WithSchemaFromModels<Order>()
            .WithResetMode(SqlResetMode.RecreateDatabase);
    }

    private sealed class MappedOrdersApiDefinition : DockerApiDefinition
    {
        // The identifier the other smoke tests give this project: a built image is shared per project, and named
        // after the identifier that built it first.
        public override ApiIdentifier Identifier => "orders";

        public override ContainerSource Source =>
            ContainerSource.Project("../TestFramework.Container.Web.SampleApi/TestFramework.Container.Web.SampleApi.csproj")
                .WithTargetFramework(ContainerOutputResolver.ResolveTargetFramework(typeof(AppConfigApiSmokeTests).Assembly));

        protected override void Configure(DockerApiBuilder builder) => builder
            .WithHealthPath("/health")
            .UseAppConfig<SampleApiMap>(SampleApiSettings);
    }

    private static ConfigInstance CreateConfig()
        => ConfigInstance.Create()
            .LoadWebConfig()
            .AddWebSqlModels(models => models.For<Order>()
                .Table("Orders")
                .Key(x => x.Id)
                .Identity(x => x.Id)
                .MaxLength(x => x.Name, 200))
            .Build();

    [Fact]
    public async Task The_application_writes_to_the_database_its_map_routed_it_to()
    {
        Timeline timeline = Timeline.Create()
            .Trigger(WebExt.Api.IsLive("orders", ApiAlivenessLevel.Healthy)).Label("live")
            .Trigger(WebExt.Api.Http("orders")
                .Post("api/orders")
                .WithJsonBody(Var.Const(new CreateSampleOrder("mapped-order", 3)))
                .Call()).Label("create")
            .FindArtifact("created", WebExt.ArtifactFinder.Sql.Where<Order>("mapped-sales", "Name = @name")
                .WithParameter("name", "mapped-order"))
            .Build();

        await timeline.SetupRun(CreateConfig())
            .SetEnv(DockerWebEnvironment.For<MappedSalesSqlDefinition>().Include<MappedOrdersApiDefinition>())
            .RunAsync(run =>
            {
                run.ApiStatus("create").Should().Be(HttpStatusCode.Created);
                run.SqlRow<Order>("created").Select(order => order.Quantity).Should().Be(3);

                // The document the application was started with: every key of its settings, none of their addresses.
                RunningApi api = run.EnvironmentContext.GetState<ApiComponentState>(DockerWebEnvironment.ApiComponentId)!.GetRequiredApi("orders");
                Assert.Contains($"Data Source={DockerWebDefaults.MsSqlNetworkAlias},1433", api.SettingsJson, StringComparison.Ordinal);
                Assert.Contains(AppConfigBinding.UnreachableAddress, api.SettingsJson, StringComparison.Ordinal);
                Assert.Contains("\"FastCheckout\": \"true\"", api.SettingsJson, StringComparison.Ordinal);
                Assert.DoesNotContain("example.com", api.SettingsJson, StringComparison.Ordinal);
            });
    }
}
