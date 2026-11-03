using TestFramework.Config;
using TestFramework.Core.Steps;
using Azure.Data.Tables;
using Azure.Data.Tables.Models;
using Azure.Messaging.ServiceBus;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Microsoft.Azure.Cosmos;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TestFramework.Azure;
using TestFramework.Azure.Configuration;
using TestFramework.Azure.Configuration.SpecificConfigs;
using TestFramework.Azure.DB.CosmosDb;
using TestFramework.Core.Artifacts;
using TestFramework.Azure.StorageAccount;
using TestFramework.Azure.ServiceBus;
using TestFramework.Core.Environment;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Exceptions;
using TestFramework.Core.Logging;
using TestFramework.Core.Variables;

namespace TestFramework.Container.Azure.Components;

/// <summary>
/// Empties the emulators a previous run left behind, before this run puts anything into them.
/// </summary>
/// <remarks>
/// <para>
/// The four emulator components are persistent, and in a hosted collection the persistent context hands
/// back their cached state instead of calling their <c>CreateAsync</c> again. Nothing they do at startup
/// therefore happens a second time, so there is no place inside them where a per-run reset could live.
/// This component is that place: per-run, so it runs every time, and depending on the persistent
/// components, so it runs after them. The reverse — a persistent component depending on a per-run one —
/// is what <c>ValidatePersistentClosure</c> forbids.
/// </para>
/// <para>
/// It only touches what the environment declared. Reading the configuration stores rather than
/// enumerating the emulators keeps a purge from reaching anything the run does not own, and keeps it
/// well away from the database the Service Bus emulator keeps its own state in — dropping that ends the
/// emulator, and with it the rest of the suite.
/// </para>
/// </remarks>
internal sealed class AzureResetEnvComponent(DockerAzureEnvironment owner) : DockerAzureEnvComponent
{
    private const int DrainBatchSize = 100;
    private const int MaxDrainBatches = 200;
    private static readonly TimeSpan DrainWait = TimeSpan.FromSeconds(1);

    public override EnvComponentIdentifier Id => DockerAzureEnvironment.AzureResetComponentId;

    /// <summary>
    /// Runs on every run, which is the entire point of it.
    /// </summary>
    public override EnvComponentReuseMode ReuseMode => EnvComponentReuseMode.PerRun;

    /// <summary>
    /// The emulators that resolved, so the purge runs once each of them is up.
    /// </summary>
    /// <remarks>
    /// Derived from resolution state, so it must not be read before
    /// <see cref="DockerAzureEnvironment.ResolveComponents"/> has run.
    /// </remarks>
    public override IReadOnlyList<EnvComponentIdentifier> Dependencies => owner.GetResetComponentDependencies();

    public override async Task<object?> CreateAsync(IEnvironmentProvider environment, RunContext context)
    {
        DockerAzureEnvironment dockerEnvironment = GetDockerEnvironment(environment);

        // A run that started the emulators itself has nothing to purge: they came up empty seconds ago, and created
        // the declared structure as they did. Only a run handed containers a previous run already used pays for this.
        if (!dockerEnvironment.HasReusedPersistentComponents)
        {
            context.Logger.LogInformation("Skipping the Azure reset because this run started its own emulators, so there is nothing a previous run could have left behind.");
            return null;
        }

        EnsureReusedEmulatorsServeThisRun(dockerEnvironment, context);

        // The emulators' own start-up checks did not run for this run, so the ones that read its configuration run here.
        if (dockerEnvironment.UsedServiceBusIdentifiers.Count > 0)
            dockerEnvironment.EnsureConfiguredEndpointsAreDeclared(context);

        Stopwatch stopwatch = Stopwatch.StartNew();
        if (dockerEnvironment.GetResetMode() == AzureResetMode.None)
        {
            context.Logger.LogInformation($"Skipping the Azure purge because the environment is set to {nameof(AzureResetMode)}.{nameof(AzureResetMode.None)}; the declared structure is still created.");
        }
        else
        {
            context.Logger.LogInformation("Purging the declared Azure resources so this run starts from an empty environment.");

            await RunPurgeAsync("storage", () => PurgeStorageAsync(dockerEnvironment, context), context.Logger, context.Deadline.Token).ConfigureAwait(false);
            await RunPurgeAsync("Cosmos", () => PurgeCosmosAsync(dockerEnvironment, context), context.Logger, context.Deadline.Token).ConfigureAwait(false);
            await RunPurgeAsync("Service Bus", () => PurgeServiceBusAsync(dockerEnvironment, context), context.Logger, context.Deadline.Token).ConfigureAwait(false);
            await RunPurgeAsync("SQL", () => PurgeSqlAsync(dockerEnvironment, context), context.Logger, context.Deadline.Token).ConfigureAwait(false);
        }

        // Whatever the reset mode: keeping a previous run's data is a choice about content, and an emulator an earlier
        // run started never created what only this run's definitions declare. Every step is idempotent. Not through
        // RunPurgeAsync: a purge that fails leaves data behind, which a run can live with; structure that is not put
        // back fails the run's first write, far from the reason.
        await RecreateDeclaredStructureAsync(dockerEnvironment, context).ConfigureAwait(false);

        context.Logger.LogInformation($"Finished the Azure reset in {stopwatch.Elapsed:g}.");
        return null;
    }

    /// <summary>
    /// Refuses a run whose resources include one that an emulator started by an earlier run never published an
    /// address for.
    /// </summary>
    /// <remarks>
    /// Emulators publish for every identifier a definition declares, so this only catches one the run names from
    /// configuration alone. Without the check it reaches its first step with the address an author wrote down - for a
    /// container, a placeholder - and fails there with a parse error or a hang that says nothing about why.
    /// </remarks>
    private static void EnsureReusedEmulatorsServeThisRun(DockerAzureEnvironment dockerEnvironment, RunContext context)
    {
        (string Kind, string Label, IReadOnlyCollection<string> Identifiers)[] kinds =
        [
            (AzureResourceKinds.StorageAccount, "Storage account", dockerEnvironment.UsedStorageAccountIdentifiers),
            (AzureResourceKinds.CosmosDb, "Cosmos DB", dockerEnvironment.UsedCosmosDbIdentifiers),
            (AzureResourceKinds.SqlDatabase, "SQL database", dockerEnvironment.UsedSqlDatabaseIdentifiers),
            (AzureResourceKinds.ServiceBus, "Service Bus", dockerEnvironment.UsedServiceBusIdentifiers),
        ];

        foreach ((string kind, string label, IReadOnlyCollection<string> identifiers) in kinds)
        {
            foreach (string identifier in identifiers)
            {
                if (context.Values.TryResolve(ValueRef.For(kind, identifier, ValueNames.ConnectionString), ResourceVantage.Host, out ResolvedValue? resolved)
                    && resolved!.Origin == ValueOrigin.Produced)
                {
                    continue;
                }

                throw new FrameworkConfigurationException($"{label} '{identifier}' is served by an emulator an earlier run started, which never published an address for it, so this run would reach it at the address its configuration declares.")
                {
                    RecoverySteps =
                    [
                        $"Declare '{identifier}' with a definition on the environment; every declared identifier is published when the emulator starts.",
                        "Or add it to the persistent requirements of the fixture that starts the emulators.",
                    ],
                };
            }
        }
    }

    /// <summary>
    /// Runs one resource's purge, reporting a failure instead of ending the run.
    /// </summary>
    /// <remarks>
    /// The purge is housekeeping: it exists so a reused emulator does not hand one run the data the
    /// previous run left behind. Failing the environment over it turns a soft problem into a hard
    /// one, and it punishes runs that never wanted the resource - a run-local configuration override
    /// pointing somewhere the purge cannot reach is a legitimate thing to do, and used to fail the
    /// whole run here with a bare connection error.
    ///
    /// The consequence of a skipped purge is real though, so it is reported as a warning that says
    /// what it means rather than being swallowed. Each resource is attempted independently, so one
    /// failure does not cost the others.
    /// </remarks>
    private static async Task RunPurgeAsync(string resource, Func<Task> purge, ScopedLogger logger, CancellationToken cancellationToken)
    {
        // Timed per resource. The purge as a whole was measured at six minutes with no way to tell
        // which of the four resources spent it, which is the difference between a fix and a guess.
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            await purge().ConfigureAwait(false);
            logger.LogInformation($"The {resource} purge finished in {stopwatch.Elapsed:g}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                $"The {resource} purge did not complete after {stopwatch.Elapsed:g}, so this run may still see data a previous run left behind: {exception.Message}");
        }
    }

    public override Task DeconstructAsync(object? state, IEnvironmentProvider environment, RunContext context)
    {
        // The purge owns nothing, so there is nothing to give back.
        return Task.CompletedTask;
    }

    private static async Task PurgeStorageAsync(DockerAzureEnvironment dockerEnvironment, RunContext context)
    {
        IReadOnlyCollection<string> identifiers = ServedWhereUsed(dockerEnvironment.UsedStorageAccountIdentifiers, dockerEnvironment.ServedStorageAccountIdentifiers);
        if (identifiers.Count == 0)
            return;

        // Several identifiers share the one emulator account, and one pass over it clears them all.
        foreach (string connectionString in DistinctConnectionStrings(identifiers, identifier => context.Configured<StorageAccountConfig>(identifier).ConnectionString))
        {
            await PurgeBlobContainersAsync(connectionString, context.Logger, context.Deadline.Token).ConfigureAwait(false);
            await PurgeTablesAsync(connectionString, context.Logger, context.Deadline.Token).ConfigureAwait(false);
            await PurgeQueuesAsync(connectionString, context.Logger, context.Deadline.Token).ConfigureAwait(false);
        }
    }

    private static async Task PurgeBlobContainersAsync(string connectionString, ScopedLogger logger, CancellationToken cancellationToken)
    {
        BlobServiceClient serviceClient = new(connectionString);
        List<string> names = [];
        await foreach (BlobContainerItem item in serviceClient.GetBlobContainersAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            names.Add(item.Name);

        foreach (string name in names.OrderBy(x => x, StringComparer.Ordinal))
            await serviceClient.DeleteBlobContainerAsync(name, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (names.Count > 0)
            logger.LogInformation($"Deleted {names.Count} blob container(s): {string.Join(", ", names.OrderBy(x => x, StringComparer.Ordinal))}.");
    }

    private static async Task PurgeTablesAsync(string connectionString, ScopedLogger logger, CancellationToken cancellationToken)
    {
        TableServiceClient serviceClient = new(connectionString);
        List<string> names = [];
        await foreach (TableItem item in serviceClient.QueryAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            names.Add(item.Name);

        foreach (string name in names.OrderBy(x => x, StringComparer.Ordinal))
            await serviceClient.DeleteTableAsync(name, cancellationToken).ConfigureAwait(false);

        if (names.Count > 0)
            logger.LogInformation($"Deleted {names.Count} table(s): {string.Join(", ", names.OrderBy(x => x, StringComparer.Ordinal))}.");
    }

    private static async Task PurgeQueuesAsync(string connectionString, ScopedLogger logger, CancellationToken cancellationToken)
    {
        // A queue is deleted lazily by the service and its name stays unusable for a while afterwards,
        // so the messages go and the queue stays.
        QueueServiceClient serviceClient = new(connectionString);
        List<string> names = [];
        await foreach (QueueItem item in serviceClient.GetQueuesAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            names.Add(item.Name);

        foreach (string name in names.OrderBy(x => x, StringComparer.Ordinal))
            await serviceClient.GetQueueClient(name).ClearMessagesAsync(cancellationToken).ConfigureAwait(false);

        if (names.Count > 0)
            logger.LogInformation($"Cleared {names.Count} storage queue(s): {string.Join(", ", names.OrderBy(x => x, StringComparer.Ordinal))}.");
    }

    private static async Task PurgeCosmosAsync(DockerAzureEnvironment dockerEnvironment, RunContext context)
    {
        IReadOnlyCollection<string> identifiers = ServedWhereUsed(dockerEnvironment.UsedCosmosDbIdentifiers, dockerEnvironment.ServedCosmosDbIdentifiers);
        if (identifiers.Count == 0)
            return;

        ScopedLogger logger = context.Logger;
        CancellationToken cancellationToken = context.Deadline.Token;

        foreach (string identifier in identifiers.OrderBy(x => x, StringComparer.Ordinal))
        {
            CosmosDbConfig config = context.Configured<CosmosDbConfig>(identifier);
            if (dockerEnvironment.CosmosPartitionKeyPathFor(identifier) is null)
            {
                logger.LogWarning($"Cosmos identifier '{identifier}' has no partition key path to create its container with, so the container was left as it is.");
                continue;
            }

            // Dropped here and put back with the rest of the declared structure: dropping the container beats
            // deleting items one at a time by a wide margin.
            try
            {
                await DeleteCosmosContainerAsync(config, logger, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                // Which endpoint was tried is the whole question when this fails, and the emulator key
                // that sits beside it in the connection string must not reach a run log.
                throw new FrameworkStateException(
                    $"The Cosmos purge for identifier '{identifier}' failed against {CosmosEmulator.DescribeEndpoint(config.ConnectionString)}.",
                    exception)
                {
                    RecoverySteps = [
                        "Recreating a container is heavy on the Linux Cosmos emulator; a machine short of memory can lose the emulator during it.",
                        $"Call {nameof(DockerAzureEnvironment.UseResetMode)}({nameof(AzureResetMode)}.{nameof(AzureResetMode.None)}) to skip the purge and keep the previous run's data.",
                    ],
                };
            }

            logger.LogInformation($"Dropped the Cosmos container for '{identifier}': {config.DatabaseName}/{config.ContainerName}.");
        }
    }

    private static async Task DeleteCosmosContainerAsync(CosmosDbConfig config, ScopedLogger logger, CancellationToken cancellationToken)
    {
        using CosmosClient client = new(config.ConnectionString, CosmosEmulator.ClientOptions());

        try
        {
            await client.GetContainer(config.DatabaseName, config.ContainerName).DeleteContainerAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            // Nothing to purge is a perfectly good outcome.
            logger.LogInformation($"The Cosmos container '{config.DatabaseName}/{config.ContainerName}' did not exist yet.");
        }
    }

    private static async Task PurgeServiceBusAsync(DockerAzureEnvironment dockerEnvironment, RunContext context)
    {
        IReadOnlyCollection<string> identifiers = dockerEnvironment.UsedServiceBusIdentifiers;
        if (identifiers.Count == 0)
            return;

        ScopedLogger logger = context.Logger;
        CancellationToken cancellationToken = context.Deadline.Token;

        // The emulator builds its topology from the config file it was started with, so deleting and
        // recreating an entity would leave it with a topology it never agreed to. Messages go, the
        // entities stay.
        foreach (string identifier in identifiers.OrderBy(x => x, StringComparer.Ordinal))
        {
            ServiceBusConfig config = context.Configured<ServiceBusConfig>(identifier);
            await using ServiceBusClient client = new(config.ConnectionString);

            if (config.IsQueue)
            {
                await DrainAsync(client, config.QueueName!, subscriptionName: null, identifier, logger, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (config.IsTopic && !string.IsNullOrEmpty(config.SubscriptionName))
            {
                await DrainAsync(client, config.TopicName!, config.SubscriptionName, identifier, logger, cancellationToken).ConfigureAwait(false);
                continue;
            }

            logger.LogWarning($"Service Bus identifier '{identifier}' names neither a queue nor a topic subscription, so nothing was drained for it.");
        }
    }

    private static async Task DrainAsync(ServiceBusClient client, string entityName, string? subscriptionName, string identifier, ScopedLogger logger, CancellationToken cancellationToken)
    {
        // The administration client can create and delete entities but cannot empty one, so the only
        // way to purge is to be a consumer that throws everything away.
        int active = await DrainReceiverAsync(client, entityName, subscriptionName, SubQueue.None, cancellationToken).ConfigureAwait(false);
        int deadLettered = await DrainReceiverAsync(client, entityName, subscriptionName, SubQueue.DeadLetter, cancellationToken).ConfigureAwait(false);

        if (active > 0 || deadLettered > 0)
        {
            string path = subscriptionName is null ? entityName : $"{entityName}/{subscriptionName}";
            logger.LogInformation($"Drained {active} message(s) and {deadLettered} dead-lettered message(s) from '{path}' for Service Bus identifier '{identifier}'.");
        }
    }

    private static async Task<int> DrainReceiverAsync(ServiceBusClient client, string entityName, string? subscriptionName, SubQueue subQueue, CancellationToken cancellationToken)
    {
        ServiceBusReceiverOptions options = new()
        {
            ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete,
            SubQueue = subQueue,
        };

        await using ServiceBusReceiver receiver = subscriptionName is null
            ? client.CreateReceiver(entityName, options)
            : client.CreateReceiver(entityName, subscriptionName, options);

        int drained = 0;
        for (int batch = 0; batch < MaxDrainBatches; batch++)
        {
            IReadOnlyList<ServiceBusReceivedMessage> messages = await receiver
                .ReceiveMessagesAsync(DrainBatchSize, DrainWait, cancellationToken)
                .ConfigureAwait(false);

            if (messages.Count == 0)
                return drained;

            drained += messages.Count;
        }

        return drained;
    }

    /// <remarks>
    /// The address comes from the run, like the three purges above it. Reading it from the declared entry
    /// instead pointed the purge at whatever a person had written down - a placeholder, for a containerised
    /// server, because the port a container binds is chosen when it starts. It was the last of the four to
    /// still read a store, and it is why this one is worth saying out loud: the purge that silently does
    /// nothing is worse than the purge that fails, since the run then starts on a previous run's data.
    /// </remarks>
    private static async Task PurgeSqlAsync(DockerAzureEnvironment dockerEnvironment, RunContext context)
    {
        IReadOnlyCollection<string> identifiers = ServedWhereUsed(dockerEnvironment.UsedSqlDatabaseIdentifiers, dockerEnvironment.ServedSqlDatabaseIdentifiers);
        if (identifiers.Count == 0)
            return;

        ScopedLogger logger = context.Logger;
        CancellationToken cancellationToken = context.Deadline.Token;

        foreach (string identifier in identifiers.OrderBy(x => x, StringComparer.Ordinal))
        {
            SqlDatabaseConfig config = context.Configured<SqlDatabaseConfig>(identifier);
            string databaseName = config.DatabaseName;

            if (SqlDatabaseLifecycle.IsProtected(databaseName))
            {
                // The Service Bus emulator keeps its own state in this server. Dropping its database
                // takes the emulator down with it, in the middle of the suite.
                logger.LogWarning($"SQL identifier '{identifier}' names the reserved database '{databaseName}', which the purge never touches.");
                continue;
            }

            await SqlDatabaseLifecycle.RecreateAsync(config.ConnectionString, databaseName, cancellationToken).ConfigureAwait(false);

            logger.LogInformation($"Recreated the SQL database '{databaseName}' for identifier '{identifier}'.");
        }
    }


    /// <summary>
    /// Puts back everything the definitions declare, after the purge took it all away - or, with the purge off,
    /// creates whatever of it is missing.
    /// </summary>
    /// <remarks>
    /// The reset's contract: delete everything, re-create what is declared. Undeclared leftovers cannot survive into
    /// the next run, and a run never relies on the run before it having created what it uses.
    /// </remarks>
    private static async Task RecreateDeclaredStructureAsync(DockerAzureEnvironment dockerEnvironment, RunContext context)
    {
        ScopedLogger logger = context.Logger;
        CancellationToken cancellationToken = context.Deadline.Token;

        foreach (string identifier in ServedWhereUsed(dockerEnvironment.UsedStorageAccountIdentifiers, dockerEnvironment.ServedStorageAccountIdentifiers))
        {
            (IReadOnlyCollection<string> blobContainers, IReadOnlyCollection<string> tables) = dockerEnvironment.StorageStructureFor(context, identifier);
            string connectionString = context.Configured<StorageAccountConfig>(identifier).ConnectionString;
            await DeclaredStructureProvisioner.StorageAsync(identifier, connectionString, blobContainers, tables, logger, cancellationToken).ConfigureAwait(false);
        }

        foreach (string identifier in ServedWhereUsed(dockerEnvironment.UsedCosmosDbIdentifiers, dockerEnvironment.ServedCosmosDbIdentifiers))
        {
            if (dockerEnvironment.CosmosPartitionKeyPathFor(identifier) is { } partitionKeyPath)
                await DeclaredStructureProvisioner.CosmosAsync(identifier, context.Configured<CosmosDbConfig>(identifier), partitionKeyPath, logger, cancellationToken).ConfigureAwait(false);
        }

        if (dockerEnvironment.UsedSqlDatabaseIdentifiers.Count > 0)
            dockerEnvironment.RefuseSharedSchemaOwnership(context);

        foreach (string identifier in ServedWhereUsed(dockerEnvironment.UsedSqlDatabaseIdentifiers, dockerEnvironment.ServedSqlDatabaseIdentifiers))
        {
            SqlDatabaseConfig config = context.Configured<SqlDatabaseConfig>(identifier);
            if (!SqlDatabaseLifecycle.IsProtected(config.DatabaseName) && dockerEnvironment.SqlDefinitionFor(identifier) is { } definition)
                await DeclaredStructureProvisioner.SqlSchemaAsync(identifier, definition, config.ConnectionString, logger, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Every identifier an emulator serves, when this run uses that emulator at all; otherwise none.
    /// </summary>
    /// <remarks>
    /// The reset reaches only the emulators this run depends on. One the run does not use was not given to it, so
    /// its addresses are not in this run either; the next run that uses it resets it.
    /// </remarks>
    private static IReadOnlyCollection<string> ServedWhereUsed(IReadOnlyCollection<string> used, IReadOnlyCollection<string> served)
        => used.Count == 0 ? [] : served;

    private static IEnumerable<string> DistinctConnectionStrings(IEnumerable<string> identifiers, Func<string, string> select)
        => identifiers.Select(select).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal);
}
