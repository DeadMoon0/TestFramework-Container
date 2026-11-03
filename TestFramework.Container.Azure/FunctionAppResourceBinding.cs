using System.Collections.Generic;

namespace TestFramework.Container.Azure;

/// <summary>
/// One resource bound into a Function App container: which app setting receives which of its values.
/// </summary>
/// <remarks>
/// Settings are named by what they carry rather than by position. Three positional slots used to mean a
/// different value for every kind - the third was a table name for storage, a container name for Cosmos and a
/// subscription for Service Bus - so adding one value to one kind meant a fourth slot every other kind ignored.
/// A setting whose name is absent from the map is not injected.
/// </remarks>
internal sealed record FunctionAppResourceBinding(
    FunctionAppResourceBindingKind Kind,
    string ResourceIdentifier,
    IReadOnlyDictionary<FunctionAppSetting, string> SettingNames,
    DockerServiceBusEndpoint? ServiceBusEndpoint = null)
{
    /// <summary>
    /// Settings whose value the binding knows when it is declared, such as the app setting that names a declared blob
    /// container, by setting name.
    /// </summary>
    public IReadOnlyList<(string Name, string Value)> DeclaredSettings { get; init; } = [];

    public static IReadOnlyDictionary<FunctionAppSetting, string> Names(params (FunctionAppSetting Setting, string? Name)[] names)
    {
        Dictionary<FunctionAppSetting, string> map = [];
        foreach ((FunctionAppSetting setting, string? name) in names)
        {
            if (name is not null)
                map[setting] = name;
        }

        return map;
    }
}

/// <summary>The values a bound resource can hand a Function App.</summary>
internal enum FunctionAppSetting
{
    Connection,
    HostStorage,
    BlobContainerName,
    TableName,
    DatabaseName,
    ContainerName,
    EntityName,
    SubscriptionName,
}
