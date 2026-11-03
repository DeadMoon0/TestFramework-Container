using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Testcontainers.ServiceBus;
using TestFramework.Azure;
using TestFramework.Azure.Identifier;
using TestFramework.Config;
using TestFramework.Container.Azure;
using TestFramework.Core.Environment;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Steps;
using TestFramework.Core.Steps.Options;
using TestFramework.Core.Timelines;
using TestFramework.Core.Variables;
using Xunit;

namespace TestFramework.Container.Azure.Tests;

/// <summary>
/// A SQL identifier is served by the database it declares - for the test on the host and for an app in the
/// container network alike - so both work on the same rows.
/// </summary>
public class DockerSqlDatabaseAddressTests
{
    private const string DatabaseName = "orders_address_check";

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task A_SQL_identifier_is_served_by_the_database_it_declares_from_both_viewpoints()
    {
        SqlAddresses seen = new();

        await Timeline.Create()
            .Trigger(new ReadsSqlAddresses(seen))
            .Build()
            .SetupRun(ConfigInstance.Create().LoadDockerAzureConfig().Build())
            .SetEnv(DockerAzureEnvironment.For<OrdersSqlDefinition>())
            .RunAsync(run =>
            {
                Assert.Equal(DatabaseName, seen.ConnectedDatabase);

                SqlConnectionStringBuilder network = new(seen.NetworkConnectionString);
                Assert.Equal(DatabaseName, network.InitialCatalog);
                Assert.StartsWith(ServiceBusBuilder.DatabaseNetworkAlias + ",", network.DataSource, StringComparison.Ordinal);
            });
    }

    private sealed class OrdersSqlDefinition : DockerSqlDatabaseDefinition
    {
        public override SqlDatabaseIdentifier Identifier => "orders-sql";

        protected override string? DatabaseName => DockerSqlDatabaseAddressTests.DatabaseName;
    }

    private sealed class SqlAddresses
    {
        public string? ConnectedDatabase { get; set; }

        public string NetworkConnectionString { get; set; } = "";
    }

    /// <summary>Connects through the host address the run hands a test, and keeps the address an app would get.</summary>
    private sealed class ReadsSqlAddresses(SqlAddresses seen) : Step<EmptyStepResultContext>, IHasEnvironmentRequirements
    {
        public IReadOnlyCollection<EnvironmentRequirement> GetEnvironmentRequirements(VariableStore variableStore)
            => [new(AzureResourceKinds.SqlDatabase, "orders-sql")];

        public override string Name => "Reads SQL addresses";

        public override string Description => "Connects through the run's host address and records both addresses.";

        public override bool DoesReturn => false;

        public override Step<EmptyStepResultContext> Clone() => new ReadsSqlAddresses(seen).WithClonedOptions(this);

        public override StepInstance<Step<EmptyStepResultContext>, EmptyStepResultContext> GetInstance() => new(this);

        public override void DeclareIO(StepIOContract contract)
        {
        }

        public override async Task<EmptyStepResultContext?> Execute(RunContext context)
        {
            ValueRef connection = ValueRef.For(AzureResourceKinds.SqlDatabase, "orders-sql", ValueNames.ConnectionString);
            seen.NetworkConnectionString = context.Values.Require(connection, ResourceVantage.Network);

            await using SqlConnection host = new(context.Values.Require(connection, ResourceVantage.Host));
            await host.OpenAsync(context.Deadline.Token);
            await using SqlCommand command = new("SELECT DB_NAME()", host);
            seen.ConnectedDatabase = (string?)await command.ExecuteScalarAsync(context.Deadline.Token);

            return EmptyStepResultContext.Instance;
        }
    }
}
