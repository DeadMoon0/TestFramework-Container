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
        ReplaceResourceBinding(new FunctionAppResourceBinding(
            FunctionAppResourceBindingKind.StorageAccount,
            definition.Identifier,
            FunctionAppResourceBinding.Names(
                (FunctionAppSetting.Connection, binding.ConnectionSettingName),
                (FunctionAppSetting.HostStorage, binding.HostStorageSettingName),
                (FunctionAppSetting.BlobContainerName, binding.BlobContainerNameSettingName),
                (FunctionAppSetting.TableName, binding.TableNameSettingName))));
        return this;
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
        ReplaceResourceBinding(new FunctionAppResourceBinding(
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
        ReplaceResourceBinding(new FunctionAppResourceBinding(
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
        ReplaceResourceBinding(new FunctionAppResourceBinding(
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
        ReplaceResourceBinding(new FunctionAppResourceBinding(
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

    private void ReplaceResourceBinding(FunctionAppResourceBinding binding)
    {
        ResourceBindings.RemoveAll(existing => existing.Kind == binding.Kind);
        ResourceBindings.Add(binding);
    }

    private void AddServiceBusTopologySource(ServiceBusTopologySource? source)
    {
        if (source is null)
            return;

        if (ServiceBusTopologySources.Any(existing => existing.SemanticallyEquals(source)))
            return;

        ServiceBusTopologySources.Add(source);
    }
}
