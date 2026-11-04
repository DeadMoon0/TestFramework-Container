using System;
using System.Collections.Generic;
using System.Linq;
using TestFramework.Azure;
using TestFramework.Azure.Configuration;
using TestFramework.Azure.Configuration.SpecificConfigs;
using TestFramework.Azure.Identifier;
using TestFramework.Core.Environment;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Exceptions;

namespace TestFramework.Container.Azure;

public sealed partial class DockerAzureEnvironment
{
    /// <summary>
    /// The resources a Function App's own settings name through its app config map: what has to run before it, and
    /// be declared here for it to run at all.
    /// </summary>
    internal static IEnumerable<(string Kind, string Identifier)> AppConfigResources(AppConfigBinding appConfig)
        => appConfig.Targets.Select(target => (target.Kind.Name, target.Identifier))
            .Concat(appConfig.Units.Select(unit => (unit.Kind.Name, unit.Identifier)))
            .Distinct();

    /// <summary>
    /// Adds the resources the used Function Apps' settings name to the run, and reports whether that added any.
    /// </summary>
    private bool CaptureAppConfigUsage()
    {
        bool added = false;
        foreach (string identifier in UsedFunctionAppIdentifiers.ToArray())
        {
            if (!_definitionState.TryGetFunctionAppDescriptor(identifier, out FunctionAppDefinitionDescriptor? descriptor) || descriptor?.AppConfig is not { } appConfig)
                continue;

            foreach ((string kind, string resource) in AppConfigResources(appConfig))
            {
                added |= kind switch
                {
                    AzureResourceKinds.StorageAccount => _usedStorageAccountIdentifiers.Add(resource),
                    AzureResourceKinds.CosmosDb => _usedCosmosDbIdentifiers.Add(resource),
                    AzureResourceKinds.SqlDatabase => _usedSqlDatabaseIdentifiers.Add(resource),
                    AzureResourceKinds.ServiceBus => _usedServiceBusIdentifiers.Add(resource),
                    _ => false,
                };
            }
        }

        return added;
    }

    /// <summary>
    /// Refuses a used Function App whose settings name a resource or a unit this environment does not declare.
    /// </summary>
    /// <remarks>
    /// While the run is planned, because the alternative is a container that starts and is then handed an address
    /// nothing answers on - or, for a unit, a blob container nothing created. Every resource the map names has to be
    /// one a definition here serves: a configuration entry naming it would point the app at whatever the entry
    /// says, which for a test is exactly the production address the map exists to keep out.
    /// </remarks>
    private void EnsureAppConfigIsServed()
    {
        foreach (string identifier in UsedFunctionAppIdentifiers.Order(StringComparer.Ordinal))
        {
            if (_definitionState.TryGetFunctionAppDescriptor(identifier, out FunctionAppDefinitionDescriptor? descriptor) && descriptor?.AppConfig is { } appConfig)
                EnsureAppConfigIsServed(identifier, appConfig);
        }
    }

    private void EnsureAppConfigIsServed(string functionApp, AppConfigBinding appConfig)
    {
        IReadOnlyDictionary<ValueRef, IReadOnlyList<string>> keysOf = KeysByTarget(appConfig);

        foreach (AppConfigTarget target in appConfig.Targets)
        {
            string keys = string.Join(", ", keysOf[target.Ref].Select(key => $"'{key}'"));

            if (target.Kind.Name is AzureResourceKinds.FunctionApp or AzureResourceKinds.LogicApp)
            {
                throw Refusal(functionApp, appConfig, $"routes {keys} to {target.Kind.Name} '{target.Identifier}', and this environment does not hand one application the address of another.",
                    "Mark the key Unreachable(...) in the map, so the app gets an address that answers nowhere, or Keep(...) it.");
            }

            string[] declared = DeclaredIdentifiers(target.Kind.Name);
            if (!declared.Contains(target.Identifier, StringComparer.Ordinal))
            {
                throw Refusal(functionApp, appConfig, $"routes {keys} to {target.Kind.Name} '{target.Identifier}', which no definition of this environment declares.",
                    $"Include a definition that declares {target.Kind.Name} '{target.Identifier}', or route the key to one that is declared.",
                    declared);
            }

            if (EntityMismatch(target) is { } declaredEntity)
            {
                throw Refusal(functionApp, appConfig, $"routes {keys} to the {target.Value.ValueName} of Service Bus '{target.Identifier}', which is declared as {declaredEntity}.",
                    "Route the key to the entity kind the identifier is declared as - AzureServiceBusEntity.Queue(...) or .Topic(...) - or declare the identifier as that kind.");
            }
        }

        foreach (AppConfigUnit unit in appConfig.Units)
        {
            if (unit.Kind.Name != AzureResourceKinds.StorageAccount || unit.UnitKind is not (AzureAppConfig.UnitKinds.BlobContainer or AzureAppConfig.UnitKinds.Table))
            {
                throw Refusal(functionApp, appConfig, $"names the {unit.UnitKind} '{unit.Name}' of {unit.Kind.Name} '{unit.Identifier}', which is not a unit this environment creates.",
                    "Name blob containers and tables of a storage account, which the environment creates from the storage definition.");
            }

            string[] declaredAccounts = DeclaredIdentifiers(AzureResourceKinds.StorageAccount);
            if (!declaredAccounts.Contains(unit.Identifier, StringComparer.Ordinal))
            {
                throw Refusal(functionApp, appConfig, $"names the {unit.UnitKind} '{unit.Name}' of storage account '{unit.Identifier}', which no definition of this environment declares.",
                    $"Include a DockerStorageAccountDefinition for '{unit.Identifier}' that declares it in ConfigureStorage(...).",
                    declaredAccounts);
            }

            (IReadOnlyCollection<string> blobContainers, IReadOnlyCollection<string> tables) = DeclaredStorageStructure(unit.Identifier);
            IReadOnlyCollection<string> declaredUnits = unit.UnitKind == AzureAppConfig.UnitKinds.BlobContainer ? blobContainers : tables;
            if (!declaredUnits.Contains(unit.Name))
            {
                throw Refusal(functionApp, appConfig, $"names the {unit.UnitKind} '{unit.Name}' of storage account '{unit.Identifier}', which its definition does not declare, so nothing would create it.",
                    $"Declare it in ConfigureStorage(...) of the definition for '{unit.Identifier}', or correct the name in the map.",
                    [.. declaredUnits]);
            }
        }
    }

    /// <summary>
    /// The keys of the app's settings that carry each target, read off the binding by rendering it with a marker for
    /// every value - the binding names its keys only through what it renders.
    /// </summary>
    private static IReadOnlyDictionary<ValueRef, IReadOnlyList<string>> KeysByTarget(AppConfigBinding appConfig)
    {
        string marker = $"\u0001{Guid.NewGuid():N}\u0001";
        Dictionary<string, ValueRef> refs = new(StringComparer.Ordinal);
        IReadOnlyDictionary<string, string> rendered = appConfig.Render(valueRef =>
        {
            string token = $"{marker}{valueRef.ResourceKind}/{valueRef.Identifier}/{valueRef.ValueName}";
            refs[token] = valueRef;
            return token;
        });

        return rendered
            .Where(pair => refs.ContainsKey(pair.Value))
            .GroupBy(pair => refs[pair.Value], pair => pair.Key)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)[.. group.Order(StringComparer.OrdinalIgnoreCase)]);
    }

    private string[] DeclaredIdentifiers(string kind)
        => [.. _definitionState.Definitions
            .Select(definition => (definition, kind) switch
            {
                (DockerStorageAccountDefinition storage, AzureResourceKinds.StorageAccount) => storage.Identifier.Identifier,
                (DockerCosmosDbDefinition cosmos, AzureResourceKinds.CosmosDb) => cosmos.Identifier.Identifier,
                (DockerSqlDatabaseDefinition sql, AzureResourceKinds.SqlDatabase) => sql.Identifier.Identifier,
                (DockerServiceBusDefinition serviceBus, AzureResourceKinds.ServiceBus) => serviceBus.Identifier.Identifier,
                _ => null,
            })
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    /// <summary>
    /// The entity a Service Bus identifier is declared as, when a key routes to a different kind of entity of it -
    /// a queue's path for an identifier declared as a topic. <see langword="null"/> when they agree, or when the
    /// definition leaves the entity to configuration.
    /// </summary>
    private string? EntityMismatch(AppConfigTarget target)
    {
        if (target.Kind.Name != AzureResourceKinds.ServiceBus
            || target.Value.ValueName is not (AzureResourceKinds.QueueNameValue or AzureResourceKinds.TopicNameValue or AzureResourceKinds.SubscriptionNameValue)
            || !_definitionState.TryGetDefaultConfig(typeof(ServiceBusConfig), target.Identifier, out object? declared)
            || declared is not ServiceBusConfig config
            || ServiceBusEndpointOf(config) is not { } endpoint)
            return null;

        bool offered = target.Value.ValueName switch
        {
            AzureResourceKinds.QueueNameValue => endpoint.Kind == Contracts.ServiceBusEndpointKind.Queue,
            AzureResourceKinds.TopicNameValue => endpoint.Kind != Contracts.ServiceBusEndpointKind.Queue,
            _ => endpoint.Kind == Contracts.ServiceBusEndpointKind.TopicSubscription,
        };

        return offered ? null : endpoint.Kind switch
        {
            Contracts.ServiceBusEndpointKind.Queue => $"queue '{endpoint.EntityName}'",
            Contracts.ServiceBusEndpointKind.Topic => $"topic '{endpoint.EntityName}'",
            _ => $"subscription '{endpoint.SubscriptionName}' of topic '{endpoint.EntityName}'",
        };
    }

    private static FrameworkConfigurationException Refusal(string functionApp, AppConfigBinding appConfig, string what, string recovery, IReadOnlyList<string>? available = null)
        => new($"Function App '{functionApp}': {appConfig.MapName} ('{appConfig.Settings.Source}') {what}")
        {
            RecoverySteps = [recovery],
            AvailableOptions = available ?? [],
        };
}
