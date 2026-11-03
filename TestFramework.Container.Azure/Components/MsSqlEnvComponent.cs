using TestFramework.Core.Steps;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Testcontainers.MsSql;
using Testcontainers.ServiceBus;
using TestFramework.Azure.Configuration;
using TestFramework.Azure.Configuration.SpecificConfigs;
using TestFramework.Core.Artifacts;
using TestFramework.Azure;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Environment;
using TestFramework.Core.Logging;
using TestFramework.Core.Variables;

namespace TestFramework.Container.Azure.Components;

internal sealed class MsSqlEnvComponent : DockerAzureEnvComponent
{
    public override EnvComponentIdentifier Id => DockerAzureEnvironment.MsSqlComponentId;

    public override EnvComponentReuseMode ReuseMode => EnvComponentReuseMode.PersistentContext;

    public override IReadOnlyList<EnvComponentIdentifier> Dependencies => [DockerAzureEnvironment.NetworkComponentId];

    public override async Task<object?> CreateAsync(IEnvironmentProvider environment, RunContext context)
    {
        DockerAzureEnvironment dockerEnvironment = GetDockerEnvironment(environment);

        // The Service Bus emulator is backed by this very container, so a SQL-only guard would break every Service Bus run.
        if (dockerEnvironment.UsedSqlDatabaseIdentifiers.Count == 0 && dockerEnvironment.UsedServiceBusIdentifiers.Count == 0)
        {
            context.Logger.LogInformation("Skipping SQL environment setup because neither SQL nor Service Bus identifiers were requested.");
            return null;
        }

        EnvironmentResources resources = PublishOn(context);
        INetwork network = StateOf<INetwork>(context, DockerAzureEnvironment.NetworkComponentId);
        string msSqlImage = dockerEnvironment.GetMsSqlImage();

        // Recorded on the run because nobody stated it: the tag lives in this package's defaults, so a run
        // that passed could not say which image proved it and a bump would change every consumer's result
        // with no diff on their side. §5's third demand, and the reason a finished run is worth handing over.
        context.EffectiveSettings.Record(ImageSource, "mssql:Image", msSqlImage);

        // Generated per server rather than per environment instance: the login belongs to the container this
        // creation starts, and it travels in this component's state to the Service Bus emulator that shares it.
        string password = dockerEnvironment.PinnedMsSqlPassword ?? MsSqlContainerFactory.CreateMsSqlPassword();

        // Before the container starts: the names are the run's, and a refusal needs no server.
        dockerEnvironment.RefuseSharedSchemaOwnership(context);

        MsSqlContainer container = MsSqlContainerFactory.Create(
            new MsSqlContainerOptions
            {
                Image = msSqlImage,
                Password = password,
                MemoryLimitMb = dockerEnvironment.GetMsSqlMemoryLimitMb(),
                NetworkAliases = [ServiceBusBuilder.DatabaseNetworkAlias],
            },
            network);

        return await ContainerStartup.BringUpAsync(container, context.Logger, async () =>
        {
            await container.StartAsync(context.Deadline.Token).ConfigureAwait(false);

            string serverConnectionString = container.GetConnectionString();
            await ContainerReadiness.WaitForSqlAsync(serverConnectionString, dockerEnvironment.GetMsSqlReadinessTimeout(), "the SQL container", context.Deadline.Token).ConfigureAwait(false);
            ConnectionStringGuards.EnsureSql(serverConnectionString);

            // Each identifier is served by the database it declares, from both viewpoints. The server's own
            // connection string names master, and publishing that for every identifier put every test's rows in
            // master while the per-run reset recreated a database nothing connected to - and gave a Function App
            // in the same network no address it could reach. TestFramework.Container.Web's SQL component already
            // worked this way.
            foreach (string identifier in dockerEnvironment.ServedSqlDatabaseIdentifiers)
            {
                string databaseName = context.Values.Require(
                    ValueRef.For(AzureResourceKinds.SqlDatabase, identifier, AzureResourceKinds.DatabaseNameValue),
                    ResourceVantage.Host);

                string hostConnectionString = ContainerEndpoints.HostSqlConnectionString(container, databaseName, MsSqlContainerOptions.UserName, password);
                if (!SqlDatabaseLifecycle.IsProtected(databaseName))
                {
                    await SqlDatabaseLifecycle.EnsureExistsAsync(serverConnectionString, databaseName, context.Deadline.Token).ConfigureAwait(false);
                    if (dockerEnvironment.SqlDefinitionFor(identifier) is { } definition)
                        await DeclaredStructureProvisioner.SqlSchemaAsync(identifier, definition, hostConnectionString, context.Logger, context.Deadline.Token).ConfigureAwait(false);
                }

                resources.Produce(
                    AzureResourceKinds.SqlDatabaseKind,
                    identifier,
                    ValueNames.ConnectionString,
                    ResourceVantage.Host,
                    hostConnectionString);
                resources.Produce(
                    AzureResourceKinds.SqlDatabaseKind,
                    identifier,
                    ValueNames.ConnectionString,
                    ResourceVantage.Network,
                    ContainerEndpoints.NetworkSqlConnectionString(ServiceBusBuilder.DatabaseNetworkAlias, databaseName, MsSqlContainerOptions.UserName, password));
            }

            return new MsSqlRuntimeState(container, password);
        }).ConfigureAwait(false);
    }

    public override async Task DeconstructAsync(object? state, IEnvironmentProvider environment, RunContext context)
    {
        // The CLI route first, like every other container teardown in the family: disposing through
        // the client can leave a container behind when the daemon is busy.
        if (state is MsSqlRuntimeState sql)
            await ContainerDockerCommands.ForceRemoveContainerAsync(sql.Container, context.Deadline.Token).ConfigureAwait(false);
        else if (state is IAsyncDisposable asyncDisposable)
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
    }

}
