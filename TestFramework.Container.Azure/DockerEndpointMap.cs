using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using DotNet.Testcontainers.Containers;

namespace TestFramework.Container.Azure;

internal sealed class DockerEndpointMap
{
    private static readonly IReadOnlyDictionary<string, string> CanonicalConnectionStringKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["DefaultEndpointsProtocol"] = "DefaultEndpointsProtocol",
        ["AccountName"] = "AccountName",
        ["AccountKey"] = "AccountKey",
        ["BlobEndpoint"] = "BlobEndpoint",
        ["QueueEndpoint"] = "QueueEndpoint",
        ["TableEndpoint"] = "TableEndpoint",
        ["AccountEndpoint"] = "AccountEndpoint",
        ["Endpoint"] = "Endpoint",
        ["SharedAccessKeyName"] = "SharedAccessKeyName",
        ["SharedAccessKey"] = "SharedAccessKey",
        ["UseDevelopmentEmulator"] = "UseDevelopmentEmulator",
    };

    internal string GetFunctionAppBaseUrl(IContainer container)
    {
        return BuildHostEndpoint(container, 80, "http").ToString();
    }

    internal string CreateAzuriteConnectionString(IContainer container)
    {
        return $"DefaultEndpointsProtocol=http;AccountName={DockerAzureDefaults.AzuriteAccountName};AccountKey={DockerAzureDefaults.AzuriteAccountKey};BlobEndpoint={BuildHostEndpoint(container, 10000, "http", "/devstoreaccount1")};QueueEndpoint={BuildHostEndpoint(container, 10001, "http", "/devstoreaccount1")};TableEndpoint={BuildHostEndpoint(container, 10002, "http", "/devstoreaccount1")};";
    }

    internal string CreateCosmosConnectionString(IContainer container)
    {
        return $"AccountEndpoint={BuildHostEndpoint(container, 8081, "https")};AccountKey={DockerAzureDefaults.CosmosDbEmulatorAccountKey};";
    }

    internal string RewriteStorageForContainer(string connectionString)
    {
        DbConnectionStringBuilder builder = CreateBuilder(connectionString);
        builder["BlobEndpoint"] = BuildAliasEndpoint(DockerAzureEnvironment.AzuriteNetworkAlias, 10000, "http", "/devstoreaccount1").ToString();
        builder["QueueEndpoint"] = BuildAliasEndpoint(DockerAzureEnvironment.AzuriteNetworkAlias, 10001, "http", "/devstoreaccount1").ToString();
        builder["TableEndpoint"] = BuildAliasEndpoint(DockerAzureEnvironment.AzuriteNetworkAlias, 10002, "http", "/devstoreaccount1").ToString();
        return SerializeConnectionString(builder);
    }

    internal string RewriteCosmosForContainer(string connectionString)
    {
        DbConnectionStringBuilder builder = CreateBuilder(connectionString);
        builder["AccountEndpoint"] = BuildAliasEndpoint(DockerAzureEnvironment.CosmosDbNetworkAlias, 8081, "https").ToString();

        // The emulator serves a self-signed certificate for 'localhost', which no application container trusts and
        // whose name does not match the network alias. The test process handles that in its own client; an app in a
        // container only has the connection string, and the Cosmos SDK reads this switch from it - it exists for
        // the emulator.
        builder["DisableServerCertificateValidation"] = "True";
        return SerializeConnectionString(builder);
    }

    internal string RewriteServiceBusForContainer(string connectionString)
    {
        DbConnectionStringBuilder builder = CreateBuilder(connectionString);
        builder["Endpoint"] = $"sb://{DockerAzureEnvironment.ServiceBusNetworkAlias}/";
        return SerializeConnectionString(builder);
    }

    private static DbConnectionStringBuilder CreateBuilder(string connectionString)
    {
        return new DbConnectionStringBuilder
        {
            ConnectionString = connectionString,
        };
    }

    private static Uri BuildHostEndpoint(IContainer container, int internalPort, string scheme, string? path = null)
        => ContainerEndpoints.HostEndpoint(container, internalPort, scheme, path);

    private static Uri BuildAliasEndpoint(string host, int port, string scheme, string? path = null)
        => ContainerEndpoints.NetworkEndpoint(host, port, scheme, path);

    private static string SerializeConnectionString(DbConnectionStringBuilder builder)
    {
        List<string> parts = [];

        foreach (string key in builder.Keys.Cast<string>())
            parts.Add($"{GetCanonicalConnectionStringKey(key)}={builder[key]}");

        return string.Join(';', parts) + ";";
    }

    private static string GetCanonicalConnectionStringKey(string key)
    {
        return CanonicalConnectionStringKeys.TryGetValue(key, out string? canonicalKey)
            ? canonicalKey
            : key;
    }
}