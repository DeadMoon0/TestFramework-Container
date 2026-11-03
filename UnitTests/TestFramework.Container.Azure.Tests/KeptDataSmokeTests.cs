using Azure.Storage.Blobs;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TestFramework.Azure;
using TestFramework.Azure.Configuration.SpecificConfigs;
using TestFramework.Azure.Identifier;
using TestFramework.Config;
using TestFramework.Core.Environment;
using TestFramework.Core.Timelines;
using Xunit;

namespace TestFramework.Container.Azure.Tests;

[CollectionDefinition(CollectionName, DisableParallelization = true)]
public sealed class KeptDataCollectionDefinition : ICollectionFixture<KeptDataCollectionFixture>
{
    public const string CollectionName = "DockerAzureHosted.KeptData";
}

public sealed class KeptDataCollectionFixture : DockerAzureHostedCollectionFixture<KeptDataState>, IAsyncLifetime;

/// <summary>
/// An emulator shared by a collection that keeps every run's data: <see cref="AzureResetMode.None"/>.
/// </summary>
public sealed class KeptDataState : IDockerAzureHostedFixtureState
{
    public IReadOnlyList<EnvironmentRequirement> PersistentRequirements => [new(AzureResourceKinds.StorageAccount, KeptDataSmokeTests.StorageIdentifier)];

    public DockerAzureEnvironment CreateEnvironment()
        => DockerAzureEnvironment.For<KeptDataSmokeTests.KeptStorageDefinition>().UseResetMode(AzureResetMode.None);

    public ConfigInstance CreatePersistentConfig()
        => ConfigInstance.Create().LoadDockerAzureConfig().Build();
}

/// <summary>
/// Keeping a previous run's data is a choice about content. The structure a run's definitions declare is there
/// whatever the reset mode.
/// </summary>
[Collection(KeptDataCollectionDefinition.CollectionName)]
public class KeptDataSmokeTests(KeptDataCollectionFixture fixture)
{
    internal const string StorageIdentifier = "kept-storage";

    [Fact]
    [Trait("Category", "DockerSmoke")]
    public async Task ARunThatKeepsThePreviousRunsData_StillFindsEveryDeclaredContainer()
    {
        // The first run leaves a blob behind and loses a declared container; the second keeps the blob and gets
        // the container back.
        Timeline leaveAndLose = Timeline.Create()
            .Trigger(StorageProbe(async storage =>
            {
                BlobServiceClient blobs = new(storage.ConnectionString);
                await blobs.GetBlobContainerClient("kept-default").UploadBlobAsync("kept.txt", BinaryData.FromString("x"));
                await blobs.DeleteBlobContainerAsync("kept-maps");
            }))
            .Build();
        Timeline lookAgain = Timeline.Create()
            .Trigger(StorageProbe(async storage =>
            {
                BlobServiceClient blobs = new(storage.ConnectionString);
                if (!await blobs.GetBlobContainerClient("kept-default").GetBlobClient("kept.txt").ExistsAsync())
                    throw new InvalidOperationException("The previous run's blob is gone, though the environment keeps data.");
                if (!await blobs.GetBlobContainerClient("kept-maps").ExistsAsync())
                    throw new InvalidOperationException("The declared container 'kept-maps' was not created for this run.");
            }))
            .Build();

        await leaveAndLose.SetupRun().SetEnv(fixture.GetEnv()).RunAsync();
        await lookAgain.SetupRun().SetEnv(fixture.GetEnv()).RunAsync();
    }

    internal sealed class KeptStorageDefinition : DockerStorageAccountDefinition
    {
        public override StorageAccountIdentifier Identifier => StorageIdentifier;

        protected override string? BlobContainerName => "kept-default";

        protected override void ConfigureStorage(DockerStorageAccountBuilder storage)
            => storage.BlobContainer("kept-maps");
    }

    private static DeclaredStructureSmokeTests.Probe StorageProbe(Func<StorageAccountConfig, Task> check)
        => new(new EnvironmentRequirement(AzureResourceKinds.StorageAccount, StorageIdentifier), context => check(context.Configured<StorageAccountConfig>(StorageIdentifier)));
}
