using System;
using System.Collections.Generic;
using System.Linq;
using TestFramework.Core.Environment;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Exceptions;

namespace TestFramework.Container.Azure;

/// <summary>
/// Collects a Function App's resource bindings and extra app settings; passed to
/// <see cref="DockerFunctionAppDefinition"/>'s <c>Configure</c> override.
/// </summary>
/// <remarks>
/// Several resources of one kind can be bound, each under its own setting names. Every app setting has one writer:
/// two bindings that would write different values into one setting are refused when they are declared, and so is
/// <see cref="WithAppSetting"/> on a setting a binding writes, and a key of the app's own settings
/// (<see cref="UseAppConfig{TMap}"/>) that a binding or <see cref="WithAppSetting"/> also writes - in whichever order
/// they are declared.
/// </remarks>
public sealed class DockerFunctionAppBuilder
{
    private readonly Dictionary<Type, ComponentDependency> _dependencies = [];

    internal Dictionary<string, string> AdditionalSettings { get; } = [];
    internal List<ServiceBusTopologySource> ServiceBusTopologySources { get; } = [];
    internal List<FunctionAppResourceBinding> ResourceBindings { get; } = [];
    internal IReadOnlyCollection<ComponentDependency> Dependencies => _dependencies.Values;

    /// <summary>The app's own settings, mapped to the environment's resources, when <see cref="UseAppConfig{TMap}"/> declared them.</summary>
    internal AppConfigBinding? AppConfig { get; private set; }

    /// <summary>
    /// Hands the Function App every one of its own settings, as its settings file lays them out: each key that
    /// carries a resource value gets the value of the resource the map names, from inside the environment's network.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The map says once, for the solution, which keys of the app's settings carry which resource - and the app's
    /// settings say which keys there are. Nothing is typed twice, and a key the app adds later that the map does not
    /// account for refuses the definition here, instead of reaching the container with whatever value the file has.
    /// </para>
    /// <para>
    /// Each resource the map names must be declared by a definition of this environment, and each blob container or
    /// table it names must be declared by that storage definition; both are checked while the run is planned, and
    /// the resources are started before the app. The keys are written as app settings in their <c>__</c> form. A key
    /// the Functions host itself is started with, such as <c>FUNCTIONS_WORKER_RUNTIME</c>, keeps the host's value.
    /// </para>
    /// <para>
    /// For an app without a settings file, the <c>Use{Kind}</c> bindings remain.
    /// </para>
    /// </remarks>
    /// <typeparam name="TMap">The map of the app's settings onto resources.</typeparam>
    /// <param name="settings">The app's settings, such as <c>AppSettings.FromFile("local.settings.json")</c>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="FrameworkConfigurationException">The map does not account for every key, the app's settings
    /// are already mapped, or a key is also written by a binding or by <see cref="WithAppSetting"/>.</exception>
    public DockerFunctionAppBuilder UseAppConfig<TMap>(AppSettings settings)
        where TMap : AppConfigMap, new()
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (AppConfig is not null)
        {
            throw new FrameworkConfigurationException($"The Function App's settings are already mapped by {AppConfig.MapName} ('{AppConfig.Settings.Source}'); {typeof(TMap).Name} would be a second writer of the same app.")
            {
                RecoverySteps = ["Map the app's settings with one map: an app has one settings file, and one map accounts for all of it."],
            };
        }

        AppConfigBinding binding = new TMap().Bind(settings);
        foreach (string key in binding.Settings.Values.Keys)
        {
            if (AdditionalSettings.Keys.FirstOrDefault(handSet => SameSetting(handSet, key)) is { } handSet)
                throw SetByHandAndByMap(handSet, binding);

            foreach (SettingWrite write in ResourceBindings.SelectMany(Writes))
            {
                if (SameSetting(write.Name, key))
                    throw WrittenByMapAndByBinding(write.Name, binding, write.Binding);
            }
        }

        AppConfig = binding;
        return this;
    }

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
        (IReadOnlyCollection<string> blobContainers, IReadOnlyCollection<string> tables) = definition.DeclaredStructure();
        AddDependency(typeof(TStorage), binding.Ownership);
        AddResourceBinding(new FunctionAppResourceBinding(
            FunctionAppResourceBindingKind.StorageAccount,
            definition.Identifier,
            FunctionAppResourceBinding.Names(
                (FunctionAppSetting.Connection, binding.ConnectionSettingName),
                (FunctionAppSetting.HostStorage, binding.HostStorageSettingName),
                (FunctionAppSetting.BlobContainerName, binding.BlobContainerNameSettingName),
                (FunctionAppSetting.TableName, binding.TableNameSettingName)))
        {
            DeclaredSettings =
            [
                .. Declared(binding.BlobContainerSettings, blobContainers, "blob container", typeof(TStorage)),
                .. Declared(binding.TableSettings, tables, "table", typeof(TStorage)),
            ],
        });
        return this;
    }

    /// <summary>
    /// The app settings that name declared containers or tables, refusing a name the storage definition does not
    /// declare.
    /// </summary>
    /// <remarks>
    /// Carried by the binding rather than added as extra app settings, so the check every binding goes through sees
    /// them: as extra settings, a binding value written later replaced them without a word.
    /// </remarks>
    private static IEnumerable<(string Name, string Value)> Declared(IReadOnlyDictionary<string, string> settings, IReadOnlyCollection<string> declared, string kind, Type storageDefinition)
    {
        foreach ((string settingName, string name) in settings)
        {
            if (!declared.Contains(name))
                throw new FrameworkConfigurationException($"Function App setting '{settingName}' names {kind} '{name}', which {storageDefinition.Name} does not declare, so nothing would create it.")
                {
                    RecoverySteps = [$"Declare it in {storageDefinition.Name}.ConfigureStorage(...), or correct the name."],
                    AvailableOptions = [.. declared],
                };

            yield return (settingName, name);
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
    /// <remarks>
    /// A setting a binding writes is refused: the binding's value would replace this one when the host starts.
    /// </remarks>
    /// <param name="key">The setting name.</param>
    /// <param name="value">The setting value.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="FrameworkConfigurationException">A binding writes <paramref name="key"/>.</exception>
    public DockerFunctionAppBuilder WithAppSetting(string key, string value)
    {
        foreach (SettingWrite write in ResourceBindings.SelectMany(Writes))
        {
            if (SameSetting(write.Name, key))
                throw SetByHandAndByBinding(key, write.Binding);
        }

        if (AppConfig is not null && AppConfig.Settings.Values.Keys.Any(mapped => SameSetting(mapped, key)))
            throw SetByHandAndByMap(key, AppConfig);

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
    /// binding does with <c>AzureWebJobsStorage</c>. A setting set by hand has no second writer either.
    /// </remarks>
    private void AddResourceBinding(FunctionAppResourceBinding binding)
    {
        SettingWrite[] existingWrites = [.. ResourceBindings.SelectMany(Writes)];
        SettingWrite[] incomingWrites = [.. Writes(binding)];

        for (int index = 0; index < incomingWrites.Length; index++)
        {
            SettingWrite incoming = incomingWrites[index];
            if (AdditionalSettings.Keys.FirstOrDefault(key => SameSetting(key, incoming.Name)) is { } handSet)
                throw SetByHandAndByBinding(handSet, binding);

            if (AppConfig is not null && AppConfig.Settings.Values.Keys.Any(mapped => SameSetting(mapped, incoming.Name)))
                throw WrittenByMapAndByBinding(incoming.Name, AppConfig, binding);

            // Within one binding, two of its resource's values under one setting name are left alone - a storage
            // binding may put its connection under the host-storage name. A declared setting is checked against
            // everything the binding writes.
            IEnumerable<SettingWrite> others = existingWrites.Concat(incomingWrites.Take(index).Where(earlier => earlier.Setting is null || incoming.Setting is null));

            foreach (SettingWrite other in others)
            {
                if (SameSetting(other.Name, incoming.Name) && !WritesTheSameValue(other, incoming))
                {
                    throw new FrameworkConfigurationException(
                        $"App setting '{incoming.Name}' is bound twice with different values: by the {other.Binding.Kind} binding of '{other.Binding.ResourceIdentifier}' and by the {binding.Kind} binding of '{binding.ResourceIdentifier}'.")
                    {
                        RecoverySteps = ["Give one of the two bindings its own setting name."],
                    };
                }
            }
        }

        ResourceBindings.Add(binding);
    }

    /// <summary>One app setting a binding writes: from one of its resource's values, or a value it declared.</summary>
    private readonly record struct SettingWrite(string Name, FunctionAppResourceBinding Binding, FunctionAppSetting? Setting, string? DeclaredValue);

    private static IEnumerable<SettingWrite> Writes(FunctionAppResourceBinding binding)
        => binding.SettingNames.Select(pair => new SettingWrite(pair.Value, binding, pair.Key, null))
            .Concat(binding.DeclaredSettings.Select(pair => new SettingWrite(pair.Name, binding, null, pair.Value)));

    // App settings reach the host as environment variables, whose names Windows and the Functions host compare
    // without regard to case, and which .NET configuration reads with '__' as ':' - so 'A__B' and 'A:B' are one setting.
    private static bool SameSetting(string left, string right)
        => string.Equals(ConfigurationForm(left), ConfigurationForm(right), StringComparison.OrdinalIgnoreCase);

    private static string ConfigurationForm(string key) => key.Replace("__", ":", StringComparison.Ordinal);

    private static FrameworkConfigurationException SetByHandAndByMap(string key, AppConfigBinding map)
        => new($"App setting '{key}' is set with WithAppSetting and is a key of the app's own settings, which {map.MapName} writes from '{map.Settings.Source}'.")
        {
            RecoverySteps = ["Leave the key to the map - Keep(...) it there to hand the app the value its settings have - or remove WithAppSetting."],
        };

    private static FrameworkConfigurationException WrittenByMapAndByBinding(string key, AppConfigBinding map, FunctionAppResourceBinding binding)
        => new($"App setting '{key}' is a key of the app's own settings, which {map.MapName} writes from '{map.Settings.Source}', and is written by the {binding.Kind} binding of '{binding.ResourceIdentifier}'.")
        {
            RecoverySteps = ["Let the map carry the key - Value(...) routes it to the resource the binding names - and drop the binding, or give the binding another setting name."],
        };

    private static bool WritesTheSameValue(SettingWrite left, SettingWrite right)
        => (left.Setting, right.Setting) switch
        {
            ({ } leftSetting, { } rightSetting) => WritesTheSameValue(left.Binding, leftSetting, right.Binding, rightSetting),
            (null, null) => string.Equals(left.DeclaredValue, right.DeclaredValue, StringComparison.Ordinal),
            _ => false,
        };

    private static FrameworkConfigurationException SetByHandAndByBinding(string key, FunctionAppResourceBinding binding)
        => new($"App setting '{key}' is set with WithAppSetting and written by the {binding.Kind} binding of '{binding.ResourceIdentifier}'; the binding's value would replace the one set by hand.")
        {
            RecoverySteps = ["Leave the setting to the binding, or give the binding another setting name for it."],
        };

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
