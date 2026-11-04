using TestFramework.Core.Steps;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TestFramework.Core.Artifacts;
using TestFramework.Azure;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Environment;
using TestFramework.Core.Logging;
using TestFramework.Core.Variables;

namespace TestFramework.Container.Azure.Components;

internal sealed class AzuriteEnvComponent : DockerAzureEnvComponent
{
    public override EnvComponentIdentifier Id => DockerAzureEnvironment.AzuriteComponentId;

    public override EnvComponentReuseMode ReuseMode => EnvComponentReuseMode.PersistentContext;

    public override IReadOnlyList<EnvComponentIdentifier> Dependencies => [DockerAzureEnvironment.NetworkComponentId];

    public override async Task<object?> CreateAsync(IEnvironmentProvider environment, RunContext context)
    {
        DockerAzureEnvironment dockerEnvironment = GetDockerEnvironment(environment);
        if (dockerEnvironment.UsedStorageAccountIdentifiers.Count == 0)
        {
            context.Logger.LogInformation("Skipping Azurite environment setup because no storage identifiers were requested.");
            return null;
        }

        EnvComponentResourceGuard.EnsureSupplied(context, AzureResourceKinds.StorageAccountKind, dockerEnvironment.UsedStorageAccountIdentifiers, "Azurite environment setup");
        INetwork network = StateOf<INetwork>(context, DockerAzureEnvironment.NetworkComponentId);
        string azuriteImage = dockerEnvironment.GetAzuriteImage();

        // Recorded on the run because nobody stated it: the tag lives in this package's defaults, so a run
        // that passed could not say which image proved it and a bump would change every consumer's result
        // with no diff on their side. §5's third demand, and the reason a finished run is worth handing over.
        context.EffectiveSettings.Record(ImageSource, "azurite:Image", azuriteImage);

        IContainer container = new ContainerBuilder(azuriteImage)
            .WithNetwork(network)
            .WithNetworkAliases(DockerAzureEnvironment.AzuriteNetworkAlias)
            .WithPortBinding(10000, true)
            .WithPortBinding(10001, true)
            .WithPortBinding(10002, true)
            .WithCreateParameterModifier(ContainerPortBinding.Apply)
            .WithCommand("azurite", "--blobHost", "0.0.0.0", "--queueHost", "0.0.0.0", "--tableHost", "0.0.0.0", "--skipApiVersionCheck")
            .Build();

        return await ContainerStartup.BringUpAsync(container, context.Logger, async () =>
        {
            await container.StartAsync(context.Deadline.Token).ConfigureAwait(false);

            string connectionString = dockerEnvironment.GetEndpointMap().CreateAzuriteConnectionString(container);
            ConnectionStringGuards.EnsureAzurite(connectionString);
            string networkConnectionString = dockerEnvironment.GetEndpointMap().RewriteStorageForContainer(connectionString);

            // Published rather than written back into the Azure package's configuration store. That store holds
            // what a person declared, and a mapped port is not something a person can declare - it is chosen when
            // the container starts. Where a resource ended up belongs to the run.
            foreach (string identifier in dockerEnvironment.ServedStorageAccountIdentifiers)
            {
                PublishOn(context).Produce(
                    AzureResourceKinds.StorageAccountKind,
                    identifier,
                    ValueNames.ConnectionString,
                    ResourceVantage.Host,
                    connectionString);

                // And the address a container on the network reaches it by, so an app is handed the emulator's own
                // answer rather than each reader rewriting the host's.
                PublishOn(context).Produce(
                    AzureResourceKinds.StorageAccountKind,
                    identifier,
                    ValueNames.ConnectionString,
                    ResourceVantage.Network,
                    networkConnectionString);

                (IReadOnlyCollection<string> blobContainers, IReadOnlyCollection<string> tables) = dockerEnvironment.StorageStructureFor(context, identifier);
                await DeclaredStructureProvisioner.StorageAsync(identifier, connectionString, blobContainers, tables, context.Logger, context.Deadline.Token).ConfigureAwait(false);
            }

            return container;
        }).ConfigureAwait(false);
    }

    public override async Task DeconstructAsync(object? state, IEnvironmentProvider environment, RunContext context)
    {
        if (state is IContainer container)
        {
            await ForceRemoveContainerAsync(container, context.Deadline.Token).ConfigureAwait(false);
        }
        else if (state is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
    }
}