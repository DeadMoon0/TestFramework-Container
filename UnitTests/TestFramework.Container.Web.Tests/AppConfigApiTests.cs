using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using TestFramework.Container.Sources;
using TestFramework.Container.Web.Components;
using TestFramework.Core.Environment;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Exceptions;
using TestFramework.Core.Steps;
using TestFramework.Web;
using TestFramework.Web.Identifier;
using TestFramework.Web.Sql;
using TestFramework.Web.Stub;
using TestFramework.Web.Stub.Mappings;
using Xunit;

namespace TestFramework.Container.Web.Tests;

/// <summary>
/// An application's own settings, described once by a map, are written into its settings document from the
/// environment: every key accounted for, every resource one the environment serves, no key with two writers.
/// </summary>
public class AppConfigApiTests
{
    /// <summary>The settings file of an orders application, as it would be deployed.</summary>
    internal const string OrdersApiSettingsJson = """
        {
          "ConnectionStrings": { "Sales": "Server=sales-prod.example.com;Database=Sales;Integrated Security=true" },
          "Services": { "Payments": { "BaseUrl": "https://payments.example.com/" } },
          "Pricing": { "BaseUrl": "https://pricing.example.com/" },
          "Features": { "FastCheckout": "true" }
        }
        """;

    internal static AppSettings OrdersApiSettings => AppSettings.FromJson(OrdersApiSettingsJson, "orders appsettings.json");

    private const string SalesNetwork = "Data Source=mssql,1433;Initial Catalog=SalesDb;User ID=sa;Password=pw;TrustServerCertificate=True";

    [Fact]
    public void An_apis_settings_are_written_from_the_environment_it_runs_in()
    {
        DockerApiSpec spec = new OrdersApiDefinition().Build();

        IReadOnlyDictionary<string, string> settings = new ApiEnvComponent().ComposeSettings(StartedEnvironment(), spec);

        Assert.Equal(SalesNetwork, settings["ConnectionStrings:Sales"]);
        Assert.Equal("http://stub-payments:8080/", settings["Services:Payments:BaseUrl"]);
        Assert.Equal(AppConfigBinding.UnreachableAddress, settings["Pricing:BaseUrl"]);
        Assert.Equal("true", settings["Features:FastCheckout"]);
        Assert.DoesNotContain(settings.Values, value => value.Contains("example.com", StringComparison.Ordinal));
    }

    [Fact]
    public void A_key_the_map_does_not_account_for_refuses_the_definition()
    {
        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => new AppWithANewSettingDefinition().Build());

        Assert.Contains("'Reporting:BaseUrl'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("setting")]
    [InlineData("environment variable")]
    [InlineData("sql")]
    [InlineData("stub")]
    public void A_key_another_writer_also_writes_is_refused(string writer)
    {
        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => new TwoWritersDefinition(writer).Build());

        Assert.Contains(nameof(OrdersApiMap), refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void An_application_is_mapped_by_one_map()
    {
        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => new TwoMapsDefinition().Build());

        Assert.Contains(nameof(OrdersApiMap), refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void A_database_no_definition_declares_is_refused_when_the_run_is_planned()
    {
        DockerWebEnvironment environment = new DockerWebEnvironment().IncludeStub<PaymentsStubDefinition>().Include<OrdersApiDefinition>();

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => environment.ResolveComponents([], []));

        Assert.Contains(nameof(OrdersApiMap), refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("'ConnectionStrings:Sales'", refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("'sales'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Another_applications_address_is_refused_when_the_run_is_planned()
    {
        DockerWebEnvironment environment = DockerWebEnvironment.For<CallsAnotherApiDefinition>();

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => environment.ResolveComponents([], []));

        Assert.Contains("'Billing:BaseUrl'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void A_fully_declared_environment_plans()
    {
        DockerWebEnvironment environment = OrdersEnvironment();

        IReadOnlyCollection<EnvComponentIdentifier> components = environment.ResolveComponents([], []);

        Assert.Contains(DockerWebEnvironment.ApiComponentId, components);
        Assert.Contains(DockerWebEnvironment.SqlServerComponentId, components);
        Assert.Contains(DockerWebEnvironment.StubComponentId, components);
    }

    private static DockerWebEnvironment OrdersEnvironment()
        => DockerWebEnvironment.For<SalesSqlDefinition>().IncludeStub<PaymentsStubDefinition>().Include<OrdersApiDefinition>();

    /// <summary>The run once the database and the stub have started: their addresses from inside the network.</summary>
    private static RunContext StartedEnvironment()
        => RunContext.Detached(new ServiceCollection()
            .AddSingleton<IResourceNodeSource>(new Started())
            .BuildServiceProvider());

    private sealed class Started : DeclaredNodeSource
    {
        public override string SourceName => "Started containers";

        protected override IEnumerable<DeclaredResource> Declarations =>
        [
            new()
            {
                Kind = WebResourceKinds.SqlKind,
                Identifier = "sales",
                Values = new Dictionary<ValueKey, string>
                {
                    [new ValueKey(ValueNames.ConnectionString, ResourceVantage.Host)] = "Data Source=127.0.0.1,51433;Initial Catalog=SalesDb;User ID=sa;Password=pw;TrustServerCertificate=True",
                    [new ValueKey(ValueNames.ConnectionString, ResourceVantage.Network)] = SalesNetwork,
                },
                DeclaredBy = SourceName,
            },
            new()
            {
                Kind = WebResourceKinds.StubKind,
                Identifier = "payments",
                Values = new Dictionary<ValueKey, string>
                {
                    [new ValueKey(ValueNames.BaseUrl, ResourceVantage.Host)] = "http://127.0.0.1:58080/",
                    [new ValueKey(ValueNames.BaseUrl, ResourceVantage.Network)] = "http://stub-payments:8080/",
                },
                DeclaredBy = SourceName,
            },
        ];
    }

    /// <summary>The orders application's settings layout, mapped once.</summary>
    internal sealed class OrdersApiMap : AppConfigMap
    {
        protected override void Map(AppConfigMapBuilder map) => map
            .Value("ConnectionStrings:Sales", _ => AppConfigTarget.Of(WebResourceKinds.SqlKind, ValueNames.ConnectionString, "sales"))
            .Value("Services:Payments:BaseUrl", _ => AppConfigTarget.Of(WebResourceKinds.StubKind, ValueNames.BaseUrl, "payments"))
            .Unreachable("Pricing:BaseUrl")
            .Keep("Features:FastCheckout");
    }

    private sealed class SalesSqlDefinition : DockerSqlDefinition
    {
        public override SqlIdentifier Identifier => "sales";

        protected override void Configure(DockerSqlBuilder builder) => builder.WithDatabase("SalesDb");
    }

    private sealed class PaymentsStubDefinition : StubDefinition
    {
        public override StubIdentifier Identifier => "payments";

        protected override void Configure(StubMappingBuilder builder)
        {
        }
    }

    private abstract class OrdersApi : DockerApiDefinition
    {
        public override ApiIdentifier Identifier => "orders";

        public override ContainerSource Source => ContainerSource.Directory(AppContext.BaseDirectory);
    }

    private sealed class OrdersApiDefinition : OrdersApi
    {
        protected override void Configure(DockerApiBuilder builder) => builder.UseAppConfig<OrdersApiMap>(OrdersApiSettings);
    }

    private sealed class AppWithANewSettingDefinition : OrdersApi
    {
        protected override void Configure(DockerApiBuilder builder) => builder.UseAppConfig<OrdersApiMap>(AppSettings.From(
            new Dictionary<string, string>(OrdersApiSettings.Values) { ["Reporting:BaseUrl"] = "https://reporting.example.com/" },
            "orders appsettings.json with a new key"));
    }

    private sealed class TwoWritersDefinition(string writer) : OrdersApi
    {
        protected override void Configure(DockerApiBuilder builder)
        {
            builder.UseAppConfig<OrdersApiMap>(OrdersApiSettings);
            _ = writer switch
            {
                "setting" => builder.WithSetting("features:fastcheckout", "false"),
                "environment variable" => builder.WithEnvironmentVariable("Features__FastCheckout", "false"),
                "sql" => builder.UseSql<SalesSqlDefinition>("ConnectionStrings:Sales"),
                _ => builder.UseStub<PaymentsStubDefinition>("Services__Payments__BaseUrl"),
            };
        }
    }

    private sealed class TwoMapsDefinition : OrdersApi
    {
        protected override void Configure(DockerApiBuilder builder) => builder
            .UseAppConfig<OrdersApiMap>(OrdersApiSettings)
            .UseAppConfig<OrdersApiMap>(OrdersApiSettings);
    }

    private sealed class BillingMap : AppConfigMap
    {
        protected override void Map(AppConfigMapBuilder map)
            => map.Value("Billing:BaseUrl", _ => AppConfigTarget.Of(WebResourceKinds.RestApiKind, ValueNames.BaseUrl, "billing"));
    }

    private sealed class CallsAnotherApiDefinition : OrdersApi
    {
        protected override void Configure(DockerApiBuilder builder) => builder.UseAppConfig<BillingMap>(AppSettings.From(
            new Dictionary<string, string> { ["Billing:BaseUrl"] = "https://billing.example.com/" },
            "billing settings"));
    }
}
