using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TestFramework.Azure.Configuration.SpecificConfigs;
using TestFramework.Azure.DB.CosmosDb;
using TestFramework.Core.Exceptions;
using TestFramework.Core.Logging;

namespace TestFramework.Container.Azure;

/// <summary>
/// Creates the structure definitions declare: blob containers, tables, Cosmos containers and SQL schema.
/// </summary>
/// <remarks>
/// <para>
/// The one routine for it, called when an emulator starts and again after every reset, so a run never depends on
/// which run started the emulator, nor on an artifact having created what it writes into. Every operation is
/// idempotent: something that already exists is left as it is.
/// </para>
/// <para>
/// A failure is the run's failure. A run on missing structure would fail later anyway, at the first step that writes
/// into it, with a message about that step rather than about the structure.
/// </para>
/// </remarks>
internal static class DeclaredStructureProvisioner
{
    internal static async Task StorageAsync(string identifier, string connectionString, IReadOnlyCollection<string> blobContainers, IReadOnlyCollection<string> tables, ScopedLogger logger, CancellationToken cancellationToken)
    {
        if (blobContainers.Count == 0 && tables.Count == 0)
            return;

        await Provision($"storage account '{identifier}'", async () =>
        {
            BlobServiceClient blobs = new(connectionString);
            foreach (string name in blobContainers)
                await blobs.GetBlobContainerClient(name).CreateIfNotExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

            TableServiceClient tableService = new(connectionString);
            foreach (string name in tables)
                await tableService.CreateTableIfNotExistsAsync(name, cancellationToken).ConfigureAwait(false);
        }, logger, $"blob container(s) [{string.Join(", ", blobContainers)}], table(s) [{string.Join(", ", tables)}]").ConfigureAwait(false);
    }

    internal static Task CosmosAsync(string identifier, CosmosDbConfig config, string partitionKeyPath, ScopedLogger logger, CancellationToken cancellationToken)
        => Provision(
            $"Cosmos DB '{identifier}'",
            () => CosmosSchema.EnsureExistsAsync(config, partitionKeyPath, cancellationToken),
            logger,
            $"{config.DatabaseName}/{config.ContainerName} ({partitionKeyPath})");

    /// <summary>
    /// Creates a database's schema from its definition's context: by its migrations, or from its model when it has
    /// none.
    /// </summary>
    internal static async Task SqlSchemaAsync(string identifier, DockerSqlDatabaseDefinition definition, string connectionString, ScopedLogger logger, CancellationToken cancellationToken)
    {
        if (definition.CreateSchemaContext(connectionString) is not { } context)
            return;

        await using (context.ConfigureAwait(false))
        {
            bool migrations = context.Database.GetMigrations().Any();
            await Provision($"SQL database '{identifier}'", async () =>
            {
                if (migrations)
                {
                    await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
                }
                else if (!await context.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false))
                {
                    // The database existed - the container created it empty, or an earlier run already created these
                    // tables. The create script is one transaction, so a table that exists rolls back all of it: that
                    // is only "kept" because no other context creates tables here, which including the definitions
                    // refuses (DockerSqlDatabaseDefinition.RefuseSharedSchemaOwnership).
                    try
                    {
                        await context.Database.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Microsoft.Data.SqlClient.SqlException exception) when (exception.Number == 2714)
                    {
                        logger.LogInformation($"Some tables of SQL database '{identifier}' existed already, and were kept.");
                    }
                }
            }, logger, migrations ? $"schema by the migrations of {context.GetType().Name}" : $"schema from the model of {context.GetType().Name}").ConfigureAwait(false);
        }
    }

    private static async Task Provision(string target, Func<Task> provision, ScopedLogger logger, string what)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            await provision().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RequestFailedException or DbUpdateException or Microsoft.Data.SqlClient.SqlException or Microsoft.Azure.Cosmos.CosmosException)
        {
            throw new FrameworkStateException($"Creating the declared structure of {target} failed: {what}. A run on missing structure would fail later at the first step that writes into it.", exception)
            {
                RecoverySteps = ["Check the names against the service's rules (a blob container name is lower case, 3 to 63 characters).", "Check the container's log for why it refused."],
            };
        }

        logger.LogInformation($"Created the declared structure of {target}: {what} in {stopwatch.Elapsed:g}.");
    }
}
