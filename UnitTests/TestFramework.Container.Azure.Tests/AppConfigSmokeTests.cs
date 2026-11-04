using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using TestFramework.Azure;
using TestFramework.Core.Environment;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Steps;
using TestFramework.Core.Steps.Options;
using TestFramework.Core.Timelines;
using TestFramework.Core.Variables;
using Xunit;

namespace TestFramework.Container.Azure.Tests;

/// <summary>
/// The settings an app config map writes reach the Functions host running in Docker, and the app reads them.
/// </summary>
/// <remarks>
/// The smoke collection's <c>func</c> app maps the orders settings file onto the collection's emulators; it asks the
/// app itself, through a function that answers with one of its settings as the app's configuration reads it.
/// </remarks>
[Collection(DockerAzureSmokeCollectionDefinition.CollectionName)]
public class AppConfigSmokeTests(DockerAzureSmokeCollectionFixture fixture)
{
    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task The_app_reads_the_settings_its_map_wrote_from_the_environment()
    {
        Dictionary<string, string?> seen = [];

        await Timeline.Create()
            .Trigger(new ReadsAppSettings(seen,
                "ServiceBus:ConnectionString",
                "ServiceBus:Entities:OrdersOut:EntityPath",
                "ServiceBus:Entities:BillingIn:Subscription",
                "Storage:InvoiceContainer",
                "Pricing:BaseUrl",
                "Features:FastCheckout"))
            .WithTimeout(TimeSpan.FromMinutes(1))
            .Build()
            .SetupRun()
            .SetEnv(fixture.GetEnv())
            .RunAsync(run =>
            {
                Assert.StartsWith($"Endpoint=sb://{DockerAzureEnvironment.ServiceBusNetworkAlias}/", seen["ServiceBus:ConnectionString"], StringComparison.Ordinal);
                Assert.Equal("orders-out", seen["ServiceBus:Entities:OrdersOut:EntityPath"]);
                Assert.Equal("billing", seen["ServiceBus:Entities:BillingIn:Subscription"]);
                Assert.Equal("invoices", seen["Storage:InvoiceContainer"]);
                Assert.Equal(TestFramework.Core.Environment.Graph.AppConfigBinding.UnreachableAddress, seen["Pricing:BaseUrl"]);
                Assert.Equal("true", seen["Features:FastCheckout"]);
            });
    }

    /// <summary>Asks the running app for each setting, through the host address and function key the run holds.</summary>
    private sealed class ReadsAppSettings(Dictionary<string, string?> seen, params string[] keys) : Step<EmptyStepResultContext>, IHasEnvironmentRequirements
    {
        public IReadOnlyCollection<EnvironmentRequirement> GetEnvironmentRequirements(VariableStore variableStore)
            => [new(AzureResourceKinds.FunctionApp, "func")];

        public override string Name => "Reads app settings";

        public override string Description => "Asks the Function App for the settings it was started with.";

        public override bool DoesReturn => false;

        public override Step<EmptyStepResultContext> Clone() => new ReadsAppSettings(seen, keys).WithClonedOptions(this);

        public override StepInstance<Step<EmptyStepResultContext>, EmptyStepResultContext> GetInstance() => new(this);

        public override void DeclareIO(StepIOContract contract)
        {
        }

        public override async Task<EmptyStepResultContext?> Execute(RunContext context)
        {
            string baseUrl = context.Values.Require(ValueRef.For(AzureResourceKinds.FunctionApp, "func", ValueNames.BaseUrl), ResourceVantage.Host);
            string code = context.Values.Require(ValueRef.For(AzureResourceKinds.FunctionApp, "func", AzureResourceKinds.CodeValue), ResourceVantage.Host);

            using HttpClient client = new() { BaseAddress = new Uri(baseUrl, UriKind.Absolute) };
            foreach (string key in keys)
            {
                using HttpResponseMessage response = await client.GetAsync($"api/Setting?key={Uri.EscapeDataString(key)}&code={Uri.EscapeDataString(code)}", context.Deadline.Token);
                seen[key] = response.StatusCode == HttpStatusCode.OK ? await response.Content.ReadAsStringAsync(context.Deadline.Token) : null;
            }

            return EmptyStepResultContext.Instance;
        }
    }
}
