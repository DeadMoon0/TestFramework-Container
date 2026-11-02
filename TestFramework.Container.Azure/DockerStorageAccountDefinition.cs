using TestFramework.Azure.Configuration.SpecificConfigs;
using TestFramework.Azure.Identifier;
using System.Collections.Generic;

namespace TestFramework.Container.Azure;

/// <summary>
/// A storage account served by the Azurite container.
/// </summary>
/// <remarks>
/// When at least one container name is set, the definition declares a storage account configuration for
/// <see cref="Identifier"/> to the run; its connection string is replaced by the address Azurite publishes.
/// </remarks>
public abstract class DockerStorageAccountDefinition : DockerAzureDefinition
{
    /// <summary>
    /// The storage account identifier steps and configuration refer to.
    /// </summary>
    public abstract StorageAccountIdentifier Identifier { get; }

    /// <summary>
    /// The blob container name declared in the storage account configuration, or <c>null</c> for none.
    /// </summary>
    protected virtual string? BlobContainerName => null;

    /// <summary>
    /// The table name declared in the storage account configuration, or <c>null</c> for none.
    /// </summary>
    protected virtual string? TableName => null;

    /// <summary>
    /// Declares the blob containers and tables the environment creates in this account when Azurite starts, and again
    /// after every reset. <see cref="BlobContainerName"/> and <see cref="TableName"/> are declared already. The
    /// default declares nothing more.
    /// </summary>
    /// <remarks>
    /// Artifacts write and delete content only; they never create a container or a table. Declaring it here is what
    /// makes it exist, before the first step and for every run alike.
    /// </remarks>
    /// <param name="storage">Collects the containers and tables.</param>
    protected virtual void ConfigureStorage(DockerStorageAccountBuilder storage)
    {
    }

    /// <summary>
    /// The blob containers and tables this definition declares, its default ones included.
    /// </summary>
    internal (IReadOnlyCollection<string> BlobContainers, IReadOnlyCollection<string> Tables) DeclaredStructure()
    {
        DockerStorageAccountBuilder builder = new();
        if (BlobContainerName is not null)
            builder.BlobContainer(BlobContainerName);
        if (TableName is not null)
            builder.Table(TableName);

        ConfigureStorage(builder);
        return (builder.BlobContainers, builder.Tables);
    }

    internal StorageAccountConfig BuildConfig(string connectionString) => new()
    {
        ConnectionString = connectionString,
        BlobContainerName = BlobContainerName,
        TableName = TableName,
    };

    internal bool TryCreateDefaultConfig(out StorageAccountConfig config)
    {
        if (BlobContainerName is null && TableName is null)
        {
            config = default!;
            return false;
        }

        config = BuildConfig(DockerAzureDefaults.PlaceholderConnectionString);
        return true;
    }
}

/// <summary>
/// Collects the blob containers and tables a storage account definition declares.
/// </summary>
public sealed class DockerStorageAccountBuilder
{
    private readonly SortedSet<string> _blobContainers = new(System.StringComparer.Ordinal);
    private readonly SortedSet<string> _tables = new(System.StringComparer.Ordinal);

    internal DockerStorageAccountBuilder()
    {
    }

    /// <summary>
    /// Declares a blob container. Declaring one twice declares it once.
    /// </summary>
    /// <param name="name">The container name; must not be empty.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerStorageAccountBuilder BlobContainer(string name)
    {
        _blobContainers.Add(TopologyNames.Require(name, "Blob container"));
        return this;
    }

    /// <summary>
    /// Declares a table. Declaring one twice declares it once.
    /// </summary>
    /// <param name="name">The table name; must not be empty.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerStorageAccountBuilder Table(string name)
    {
        _tables.Add(TopologyNames.Require(name, "Table"));
        return this;
    }

    internal IReadOnlyCollection<string> BlobContainers => _blobContainers;

    internal IReadOnlyCollection<string> Tables => _tables;
}
