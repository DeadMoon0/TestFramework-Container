using TestFramework.Container.Sources;
using TestFramework.Core.Environment.Graph;
using TestFramework.Web;
using TestFramework.Web.Identifier;

namespace TestFramework.Container.Web.Readme.AppConfig;

#region snippet:api-app-config
// Written once for the solution: which keys of the application's settings carry which resource.
internal sealed class OrdersApiMap : AppConfigMap
{
    protected override void Map(AppConfigMapBuilder map) => map
        .Value("ConnectionStrings:Sales", _ => AppConfigTarget.Of(WebResourceKinds.SqlKind, ValueNames.ConnectionString, "sales"))
        .Value("Services:Payments:BaseUrl", _ => AppConfigTarget.Of(WebResourceKinds.StubKind, ValueNames.BaseUrl, "payments"))
        .Unreachable("Services:Pricing:BaseUrl")
        .Keep("Features:FastCheckout", "Logging:LogLevel:Default");
}

internal sealed class MappedOrdersApiDefinition : DockerApiDefinition
{
    public override ApiIdentifier Identifier => "orders";

    public override ContainerSource Source =>
        ContainerSource.Project("../Orders.Api/Orders.Api.csproj").WithTargetFramework("net10.0");

    protected override void Configure(DockerApiBuilder builder) => builder
        .WithHealthPath("/health")
        .UseAppConfig<OrdersApiMap>(AppSettings.FromFile("../Orders.Api/appsettings.json"));
}
#endregion
