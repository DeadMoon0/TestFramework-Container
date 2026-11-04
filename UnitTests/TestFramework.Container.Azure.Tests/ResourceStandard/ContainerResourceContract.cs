using System.Collections.Generic;
using TestFramework.Azure;

namespace TestFramework.Container.Azure.Tests.ResourceStandard;

/// <summary>
/// The Docker columns of the Azure resource standard: which resource kinds have a definition, which a Function App
/// can be bound to, and how a definition's declarations reach the app and the run's configuration.
/// </summary>
/// <remarks>
/// TestFramework.Azure's tests hold the test-authoring surface to the same standard; both key on
/// <see cref="AzureResourceKinds"/>. A cell is required or not applicable with its reason - what is missing today
/// is listed in <see cref="ContainerResourceStandardGaps"/>, which can only shrink.
/// </remarks>
internal static class ContainerResourceContract
{
    /// <summary>Every resource kind, with the stem its definition, binding and configuration are named by.</summary>
    public static IReadOnlyList<ContainerResourceKind> Kinds { get; } =
    [
        new(AzureResourceKinds.StorageAccount, "StorageAccount", Bindable: true),
        new(AzureResourceKinds.CosmosDb, "CosmosDb", Bindable: true),
        new(AzureResourceKinds.SqlDatabase, "SqlDatabase", Bindable: true),
        new(AzureResourceKinds.ServiceBus, "ServiceBus", Bindable: true),
        new(AzureResourceKinds.FunctionApp, "FunctionApp", Bindable: false),
        new(AzureResourceKinds.LogicApp, "LogicApp", Bindable: false),
    ];

    /// <summary>Kinds without a Docker definition, and why that is not a gap.</summary>
    public static IReadOnlyDictionary<string, string> NoDefinition { get; } = new Dictionary<string, string>
    {
        [AzureResourceKinds.LogicApp] = "Logic App Standard cannot run in Docker as of the last known state; revisit if that changes.",
    };

    /// <summary>Why compute kinds are never bound to a Function App.</summary>
    public const string ComputeIsNotBound =
        "A compute resource is reached over HTTP; its address is an app setting the test owns, not connection data to bind.";

    /// <summary>
    /// <c>Use</c> verbs of <see cref="TestFramework.Container.Azure.DockerFunctionAppBuilder"/> that bind no single
    /// kind, and why that is not a gap.
    /// </summary>
    public static IReadOnlyDictionary<string, string> NotKindBindings { get; } = new Dictionary<string, string>
    {
        ["UseAppConfig"] = "maps the app's own settings file onto resources of any kind, by identifier; each resource it names is still held to this contract by the kind's definition.",
    };

    /// <summary>
    /// Definition members that describe the container rather than the resource's configuration, so no
    /// configuration property mirrors them.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ContainerOnlyMembers { get; } = new Dictionary<string, string>
    {
        ["Identifier"] = "the key the definition is found by",
        ["Image"] = "the image the container runs",
        ["Source"] = "the payload mounted into the container",
        ["ModelType"] = "the document type the Cosmos container's schema is read from",
        ["TopologyConfigPath"] = "the emulator topology file",
        ["PartitionKeyPath"] = "provisioning only: the environment creates the Cosmos container with it, and a run against a deployed container reads it from the container",
    };
}

/// <param name="Kind">The <see cref="AzureResourceKinds"/> constant.</param>
/// <param name="Stem">Names <c>Docker{Stem}Definition</c>, <c>Use{Stem}</c>, <c>FunctionApp{Stem}…Binding</c> and <c>{Stem}Config</c>.</param>
/// <param name="Bindable">Data and messaging kinds are bound to a Function App; compute kinds are not (<see cref="ContainerResourceContract.ComputeIsNotBound"/>).</param>
internal sealed record ContainerResourceKind(string Kind, string Stem, bool Bindable)
{
    public override string ToString() => Stem;
}
