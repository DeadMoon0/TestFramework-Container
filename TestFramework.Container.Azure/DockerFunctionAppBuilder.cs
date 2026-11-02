using System;
using System.Collections.Generic;
using System.Linq;
using TestFramework.Core.Environment;
using TestFramework.Core.Exceptions;

namespace TestFramework.Container.Azure;

/// <summary>
/// Collects a Function App's resource bindings and extra app settings; passed to
/// <see cref="DockerFunctionAppDefinition"/>'s <c>Configure</c> override.
/// </summary>
/// <remarks>
/// Each binding kind (storage, Cosmos, Service Bus trigger, Service Bus reply) is held once: binding the same kind
/// again replaces the earlier binding.
/// </remarks>
public sealed class DockerFunctionAppBuilder
{
    private readonly Dictionary<Type, ComponentDependency> _dependencies = [];

    internal Dictionary<string, string> AdditionalSettings { get; } = [];
    internal List<ServiceBusTopologySource> ServiceBusTopologySources { get; } = [];
    internal List<FunctionAppResourceBinding> ResourceBindings { get; } = [];
    internal IReadOnlyCollection<ComponentDependency> Dependencies => _dependencies.Values;

    /// <summary>
    /// Binds a storage definition into the Function App container settings, under the template's setting names.
    /// </summary>
    /// <typeparam name="TStorage">The storage definition.</typeparam>
    /// <returns>This builder.</returns>
    public DockerFunctionAppBuilder UseStorageAccount<TStorage>()
        where TStorage : DockerStorageAccountDefinition, new()
        => UseStorageAccount<TStorage>(FunctionAppStorageAccountBinding.Default);

    /// <summary>
    /// Binds a storage definition into the Function App container settings.
    /// </summary>
    /// <typeparam name="TStorage">The storage definition.</typeparam>
    /// <param name="binding">Which app settings carry what, and whether the storage is shared.</param>
    /// <returns>This builder.</returns>
    public DockerFunctionAppBuilder UseStorageAccount<TStorage>(FunctionAppStorageAccountBinding binding)
        where TStorage : DockerStorageAccountDefinition, new()
    {
        ArgumentNullException.ThrowIfNull(binding);

        TStorage definition = new();
        AddDependency(typeof(TStorage), binding.Ownership);
        AddResourceBinding(new FunctionAppResourceBinding(
            FunctionAppResourceBindingKind.StorageAccount,
            definition.Identifier,
            FunctionAppResourceBinding.Names(
                (FunctionAppSetting.Connection, binding.ConnectionSettingName),
                (FunctionAppSetting.HostStorage, binding.HostStorageSettingName),
                (FunctionAppSetting.BlobContainerName, binding.BlobContainerNameSettingName),
                (FunctionAppSetting.TableName, binding.TableNameSettingName))));

        (IReadOnlyCollection<string> blobContainers, IReadOnlyCollection<string> tables) = definition.DeclaredStructure();
        BindDeclared(binding.BlobContainerSettings, blobContainers, "blob container", typeof(TStorage));
        BindDeclared(binding.TableSettings, tables, "table", typeof(TStorage));
        return this;
    }

    /// <summary>
    /// Names declared containers or tables in app settings, refusing one the storage definition does not declare.
    /// </summary>
    private void BindDeclared(IReadOnlyDictionary<string, string> settings, IReadOnlyCollection<string> declared, string kind, Type storageDefinition)
    {
        foreach ((string settingName, string name) in settings)
        {
            if (!declared.Contains(name))
                throw new FrameworkConfigurationException($"Function App setting '{settingName}' names {kind} '{name}', which {storageDefinition.Name} does not declare, so nothing would create it.")
                {
                    RecoverySteps = [$"Declare it in {storageDefinition.Name}.ConfigureStorage(...), or correct the name."],
                    AvailableOptions = [.. declared],
                };

            WithAppSetting(settingName, name);
        }
    }

    /// <summary>
    /// Binds a Cosmos definition into the Function App container settings, under the template's setting names.
    /// </summary>
    /// <typeparam name="TCosmos">The Cosmos definition.</typeparam>
    /// <returns>This builder.</returns>
    public DockerFunctionAppBuilder UseCosmosDb<TCosmos>()
        where TCosmos : DockerCosmosDbDefinition, new()
        => UseCosmosDb<TCosmos>(FunctionAppCosmosDbBinding.Default);

    /// <summary>
    /// Binds a Cosmos definition into the Function App container settings.
    /// </summary>
    /// <typeparam name="TCosmos">The Cosmos definition.</typeparam>
    /// <param name="binding">Which app settings carry what, and whether the emulator is shared.</param>
    /// <returns>This builder.</returns>
    public DockerFunctionAppBuilder UseCosmosDb<TCosmos>(FunctionAppCosmosDbBinding binding)
        where TCosmos : DockerCosmosDbDefinition, new()
    {
        ArgumentNullException.ThrowIfNull(binding);

        TCosmos definition = new();
        AddDependency(typeof(TCosmos), binding.Ownership);
        AddResourceBinding(new FunctionAppResourceBinding(
            FunctionAppResourceBindingKind.CosmosDb,
            definition.Identifier,
            FunctionAppResourceBinding.Names(
                (FunctionAppSetting.Connection, binding.ConnectionSettingName),
                (FunctionAppSetting.DatabaseName, binding.DatabaseNameSettingName),
                (FunctionAppSetting.ContainerName, binding.ContainerNameSettingName))));
        return this;
    }

    /// <summary>
    /// Binds a SQL database definition into the Function App container settings, under the default setting names.
    /// </summary>
    /// <typeparam name="TSql">The SQL database definition.</typeparam>
    /// <returns>This builder.</returns>
    public DockerFunctionAppBuilder UseSqlDatabase<TSql>()
        where TSql : DockerSqlDatabaseDefinition, new()
        => UseSqlDatabase<TSql>(FunctionAppSqlDatabaseBinding.Default);

    /// <summary>
    /// Binds a SQL database definition into the Function App container settings.
    /// </summary>
    /// <remarks>
    /// The app receives the in-network address of the database the definition declares - the same database the
    /// run's own SQL artifacts and contexts use - so a row the test seeds is a row the app reads.
    /// </remarks>
    /// <typeparam name="TSql">The SQL database definition.</typeparam>
    /// <param name="binding">Which app settings carry what, and whether the server is shared.</param>
    /// <returns>This builder.</returns>
    public DockerFunctionAppBuilder UseSqlDatabase<TSql>(FunctionAppSqlDatabaseBinding binding)
        where TSql : DockerSqlDatabaseDefinition, new()
    {
        ArgumentNullException.ThrowIfNull(binding);

        TSql definition = new();
        AddDependency(typeof(TSql), binding.Ownership);
        AddResourceBinding(new FunctionAppResourceBinding(
            FunctionAppResourceBindingKind.SqlDatabase,
            definition.Identifier,
            FunctionAppResourceBinding.Names(
                (FunctionAppSetting.Connection, binding.ConnectionSettingName),
                (FunctionAppSetting.DatabaseName, binding.DatabaseNameSettingName))));
        return this;
    }

    /// <summary>
    /// Binds a Service Bus endpoint as the Function App's trigger, under the template's setting names.
    /// </summary>
    /// <typeparam name="TServiceBus">The Service Bus definition.</typeparam>
    /// <param name="endpointSelector">Picks the endpoint from the definition.</param>
    /// <returns>This builder.</returns>
    public DockerFunctionAppBuilder UseServiceBusTrigger<TServiceBus>(Func<TServiceBus, DockerServiceBusEndpoint> endpointSelector)
        where TServiceBus : DockerServiceBusDefinition, new()
        => UseServiceBusTrigger(endpointSelector, FunctionAppServiceBusTriggerBinding.Default);

    /// <summary>
    /// Binds a Service Bus endpoint as the Function App's trigger.
    /// </summary>
    /// <typeparam name="TServiceBus">The Service Bus definition.</typeparam>
    /// <param name="endpointSelector">Picks the endpoint from the definition.</param>
    /// <param name="binding">Which app settings carry what, and whether the emulator is shared.</param>
    /// <returns>This builder.</returns>
    public DockerFunctionAppBuilder UseServiceBusTrigger<TServiceBus>(Func<TServiceBus, DockerServiceBusEndpoint> endpointSelector, FunctionAppServiceBusTriggerBinding binding)
        where TServiceBus : DockerServiceBusDefinition, new()
    {
        ArgumentNullException.ThrowIfNull(endpointSelector);
        ArgumentNullException.ThrowIfNull(binding);

        TServiceBus definition = new();
        DockerServiceBusEndpoint endpoint = endpointSelector(definition);
        AddDependency(typeof(TServiceBus), binding.Ownership);
        AddResourceBinding(new FunctionAppResourceBinding(
            FunctionAppResourceBindingKind.ServiceBusTrigger,
            definition.Identifier,
            FunctionAppResourceBinding.Names(
                (FunctionAppSetting.Connection, binding.ConnectionSettingName),
                (FunctionAppSetting.EntityName, binding.EntitySettingName),
                (FunctionAppSetting.SubscriptionName, binding.SubscriptionSettingName)),
            endpoint));
        AddServiceBusTopologySource(definition.GetTopologySource());
        return this;
    }

    /// <summary>
    /// Binds a Service Bus endpoint as the entity the Function App replies to, under the template's setting names.
    /// </summary>
    /// <typeparam name="TServiceBus">The Service Bus definition.</typeparam>
    /// <param name="endpointSelector">Picks the endpoint from the definition.</param>
    /// <returns>This builder.</returns>
    public DockerFunctionAppBuilder UseServiceBusReply<TServiceBus>(Func<TServiceBus, DockerServiceBusEndpoint> endpointSelector)
        where TServiceBus : DockerServiceBusDefinition, new()
        => UseServiceBusReply(endpointSelector, FunctionAppServiceBusReplyBinding.Default);

    /// <summary>
    /// Binds a Service Bus endpoint as the entity the Function App replies to.
    /// </summary>
    /// <typeparam name="TServiceBus">The Service Bus definition.</typeparam>
    /// <param name="endpointSelector">Picks the endpoint from the definition.</param>
    /// <param name="binding">Which app settings carry what, and whether the emulator is shared.</param>
    /// <returns>This builder.</returns>
    public DockerFunctionAppBuilder UseServiceBusReply<TServiceBus>(Func<TServiceBus, DockerServiceBusEndpoint> endpointSelector, FunctionAppServiceBusReplyBinding binding)
        where TServiceBus : DockerServiceBusDefinition, new()
    {
        ArgumentNullException.ThrowIfNull(endpointSelector);
        ArgumentNullException.ThrowIfNull(binding);

        TServiceBus definition = new();
        DockerServiceBusEndpoint endpoint = endpointSelector(definition);
        AddDependency(typeof(TServiceBus), binding.Ownership);
        AddResourceBinding(new FunctionAppResourceBinding(
            FunctionAppResourceBindingKind.ServiceBusReply,
            definition.Identifier,
            FunctionAppResourceBinding.Names(
                (FunctionAppSetting.Connection, binding.ConnectionSettingName),
                (FunctionAppSetting.EntityName, binding.EntitySettingName)),
            endpoint));
        AddServiceBusTopologySource(definition.GetTopologySource());
        return this;
    }

    /// <summary>
    /// Adds an app setting the Functions host container starts with. Setting the same key again replaces the value.
    /// </summary>
    /// <param name="key">The setting name.</param>
    /// <param name="value">The setting value.</param>
    /// <returns>This builder.</returns>
    public DockerFunctionAppBuilder WithAppSetting(string key, string value)
    {
        AdditionalSettings[key] = value;
        return this;
    }

    private void AddDependency(Type dependencyType, DependencyOwnership ownership)
    {
        ComponentDependency dependency = new() { ComponentType = dependencyType, Ownership = ownership };

        if (_dependencies.TryGetValue(dependencyType, out ComponentDependency? existing) && existing is not null && existing.Ownership != ownership)
            throw new FrameworkConfigurationException($"Dependency '{dependencyType.FullName}' was configured with conflicting ownership values.");

        _dependencies[dependencyType] = dependency;
    }

    /// <summary>
    /// Adds a binding, and refuses one that would write a different value into a setting another binding writes.
    /// </summary>
    /// <remarks>
    /// A Function App routinely binds several resources of one kind - two triggers, a connection under two setting
    /// names - so a second binding of a kind is added, not swapped for the first. Replacing it used to drop the
    /// earlier binding without a word, and the host then started without a setting nobody could see was missing.
    /// Two bindings may name the same setting only when they would write the same value into it, as every storage
    /// binding does with <c>AzureWebJobsStorage</c>.
    /// </remarks>
    private void AddResourceBinding(FunctionAppResourceBinding binding)
    {
        foreach ((FunctionAppSetting setting, string name) in binding.SettingNames)
        {
            foreach (FunctionAppResourceBinding existing in ResourceBindings)
            {
                foreach ((FunctionAppSetting existingSetting, string existingName) in existing.SettingNames)
                {
                    if (string.Equals(existingName, name, StringComparison.OrdinalIgnoreCase)
                        && !WritesTheSameValue(existing, existingSetting, binding, setting))
                    {
                        throw new FrameworkConfigurationException(
                            $"App setting '{name}' is bound twice with different values: by the {existing.Kind} binding of '{existing.ResourceIdentifier}' and by the {binding.Kind} binding of '{binding.ResourceIdentifier}'.")
                        {
                            RecoverySteps = ["Give one of the two bindings its own setting name."],
                        };
                    }
                }
            }
        }

        ResourceBindings.Add(binding);
    }

    // The same value is the same setting of the same resource - and for an entity or subscription name, the same
    // endpoint too. A connection is the resource's whichever endpoint the binding selected.
    private static bool WritesTheSameValue(FunctionAppResourceBinding left, FunctionAppSetting leftSetting, FunctionAppResourceBinding right, FunctionAppSetting rightSetting)
        => left.Kind == right.Kind
            && leftSetting == rightSetting
            && string.Equals(left.ResourceIdentifier, right.ResourceIdentifier, StringComparison.Ordinal)
            && (leftSetting is not (FunctionAppSetting.EntityName or FunctionAppSetting.SubscriptionName)
                || (left.ServiceBusEndpoint?.Kind == right.ServiceBusEndpoint?.Kind
                    && string.Equals(left.ServiceBusEndpoint?.EntityName, right.ServiceBusEndpoint?.EntityName, StringComparison.Ordinal)
                    && string.Equals(left.ServiceBusEndpoint?.SubscriptionName, right.ServiceBusEndpoint?.SubscriptionName, StringComparison.Ordinal)));

    private void AddServiceBusTopologySource(ServiceBusTopologySource? source)
    {
        if (source is null)
            return;

        if (ServiceBusTopologySources.Any(existing => existing.SemanticallyEquals(source)))
            return;

        ServiceBusTopologySources.Add(source);
    }
}
