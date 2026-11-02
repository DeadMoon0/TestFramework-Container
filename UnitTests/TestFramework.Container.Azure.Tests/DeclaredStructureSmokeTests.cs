using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Microsoft.Azure.Cosmos;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TestFramework.Azure;
using TestFramework.Azure.Configuration.SpecificConfigs;
using TestFramework.Azure.Extensions;
using TestFramework.Azure.Identifier;
using TestFramework.Config;
using TestFramework.Core.Environment;
using TestFramework.Core.Exceptions;
using TestFramework.Core.Steps;
using TestFramework.Core.Steps.Options;
using TestFramework.Core.Timelines;
using TestFramework.Core.Variables;
using Xunit;

namespace TestFramework.Container.Azure.Tests;

/// <summary>
/// Structure belongs to the environment: what definitions declare exists before the first step and after every reset,
/// and artifacts write content into it without creating anything.
/// </summary>
[Collection(DockerAzureSmokeCollectionDefinition.CollectionName)]
public class DeclaredStructureSmokeTests(DockerAzureSmokeCollectionFixture fixture)
{
    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task DeclaredContainersAndTables_ExistBeforeTheFirstStep_AndComeBackEmptyAfterAReset()
    {
        // The first run leaves a blob behind; the second, on the same emulator, finds the container again - empty.
        Timeline leaveSomething = Timeline.Create()
            .Trigger(StorageProbe(async storage =>
            {
                await RequireStructureAsync(storage);
                await new BlobServiceClient(storage.ConnectionString).GetBlobContainerClient("declared-maps").UploadBlobAsync("leftover.txt", BinaryData.FromString("x"));
            }))
            .Build();
        Timeline lookAgain = Timeline.Create()
            .Trigger(StorageProbe(async storage =>
            {
                await RequireStructureAsync(storage);
                if (await new BlobServiceClient(storage.ConnectionString).GetBlobContainerClient("declared-maps").GetBlobClient("leftover.txt").ExistsAsync())
                    throw new InvalidOperationException("The reset kept the previous run's blob.");
            }))
            .Build();

        (await leaveSomething.SetupRun().SetEnv(fixture.GetEnv()).RunAsync()).EnsureRanToCompletion();
        (await lookAgain.SetupRun().SetEnv(fixture.GetEnv()).RunAsync()).EnsureRanToCompletion();
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task ABlobWrittenIntoAContainerNobodyDeclared_IsRefusedWithTheReason()
    {
        Timeline timeline = Timeline.Create()
            .SetupArtifact("blob")
            .Build();

        TimelineRun run = await timeline.SetupRun()
            .SetEnv(fixture.GetEnv())
            .AddBlobArtifact("blob", "declared-storage", "nobody-declared-this", "x.txt", [1, 2, 3])
            .RunAsync();

        TimelineRunFailedException failure = Assert.Throws<TimelineRunFailedException>(() => run.EnsureRanToCompletion());
        Assert.Contains("does not exist in storage account 'declared-storage'", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task ACosmosContainer_IsCreatedWithTheDeclaredPartitionKey_WithoutAModelType()
    {
        Timeline timeline = Timeline.Create()
            .Trigger(new Probe(new EnvironmentRequirement(AzureResourceKinds.CosmosDb, "pk-cosmos"), async context =>
            {
                CosmosDbConfig config = context.Configured<CosmosDbConfig>("pk-cosmos");
                using CosmosClient client = new(config.ConnectionString, CosmosEmulator.ClientOptions());
                ContainerProperties properties = (await client.GetContainer(config.DatabaseName, config.ContainerName).ReadContainerAsync()).Resource;
                if (properties.PartitionKeyPath != "/tenantId")
                    throw new InvalidOperationException($"The container was created with partition key '{properties.PartitionKeyPath}'.");
            }))
            .WithTimeout(TimeSpan.FromMinutes(2))
            .Build();

        (await timeline.SetupRun().SetEnv(fixture.GetEnv()).RunAsync()).EnsureRanToCompletion();
    }

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task ASqlDefinitionsContext_CreatesTheSchema_AndServesItsRows_WithNoContextRegistered()
    {
        Timeline timeline = Timeline.Create()
            .SetupArtifact("note")
            .Build();

        TimelineRun run = await timeline.SetupRun()
            .SetEnv(fixture.GetEnv())
            .AddSqlDatabaseArtifact("note", "schema-sql", new Note { Text = "written through the definition's context" })
            .RunAsync();

        run.EnsureRanToCompletion();
    }

    private static async Task RequireStructureAsync(StorageAccountConfig storage)
    {
        BlobServiceClient blobs = new(storage.ConnectionString);
        foreach (string container in new[] { "declared-default", "declared-maps" })
        {
            if (!await blobs.GetBlobContainerClient(container).ExistsAsync())
                throw new InvalidOperationException($"Blob container '{container}' was not created.");
        }

        await new TableServiceClient(storage.ConnectionString).GetTableClient("declaredtable").QueryAsync<TableEntity>(maxPerPage: 1).AsPages().GetAsyncEnumerator().MoveNextAsync();
    }

    internal sealed class DeclaredStorageDefinition : DockerStorageAccountDefinition
    {
        public override StorageAccountIdentifier Identifier => "declared-storage";

        protected override string? BlobContainerName => "declared-default";

        protected override void ConfigureStorage(DockerStorageAccountBuilder storage)
            => storage.BlobContainer("declared-maps").Table("declaredtable");
    }

    internal sealed class PartitionedCosmosDefinition : DockerCosmosDbDefinition
    {
        public override CosmosDbIdentifier Identifier => "pk-cosmos";

        protected override string? DatabaseName => "pk-db";

        protected override string? ContainerName => "pk-items";

        protected override string? PartitionKeyPath => "/tenantId";
    }

    internal sealed class SchemaSqlDefinition : DockerSqlDatabaseDefinition<NotesContext>
    {
        public override SqlDatabaseIdentifier Identifier => "schema-sql";

        protected override string? DatabaseName => "notes";

        protected override NotesContext CreateContext(DbContextOptions<NotesContext> options) => new(options);
    }

    internal sealed class NotesContext(DbContextOptions<NotesContext> options) : DbContext(options)
    {
        public DbSet<Note> Notes => Set<Note>();
    }

    internal sealed class Note
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";
    }

    private static Probe StorageProbe(Func<StorageAccountConfig, Task> check)
        => new(new EnvironmentRequirement(AzureResourceKinds.StorageAccount, "declared-storage"), context => check(context.Configured<StorageAccountConfig>("declared-storage")));

    private sealed class Probe(EnvironmentRequirement requirement, Func<RunContext, Task> check) : Step<EmptyStepResultContext>, IHasEnvironmentRequirements
    {
        public override string Name => "probe";

        public override string Description => "Checks what the environment created.";

        public override bool DoesReturn => false;

        public IReadOnlyCollection<EnvironmentRequirement> GetEnvironmentRequirements(VariableStore variableStore) => [requirement];

        public override async Task<EmptyStepResultContext?> Execute(RunContext context)
        {
            await check(context);
            return EmptyStepResultContext.Instance;
        }

        public override Step<EmptyStepResultContext> Clone() => new Probe(requirement, check).WithClonedOptions(this);

        public override void DeclareIO(StepIOContract contract)
        {
        }

        public override StepInstance<Step<EmptyStepResultContext>, EmptyStepResultContext> GetInstance() => new(this);
    }
}
