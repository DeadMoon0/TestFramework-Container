using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using TestFramework.Azure.Configuration;
using TestFramework.Azure.Extensions;
using TestFramework.Azure.Identifier;
using TestFramework.Config;
using TestFramework.Container.Azure;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Steps;

namespace TestFramework.Container.Azure.Tests;

/// <summary>
/// The values a run holds once its emulators have started, put together by hand: what the environment's definitions
/// declare, with what the emulators publish over it - for reading a component's settings without starting a
/// container.
/// </summary>
internal sealed class RunValues : DeclaredNodeSource
{
    private readonly Dictionary<(string Kind, string Identifier), (ResourceKind Kind, Dictionary<ValueKey, string> Values)> resources = [];

    public override string SourceName => "Test run values";

    protected override IEnumerable<DeclaredResource> Declarations => resources.Select(resource => new DeclaredResource
    {
        Kind = resource.Value.Kind,
        Identifier = resource.Key.Identifier,
        Values = resource.Value.Values,
        DeclaredBy = SourceName,
    });

    /// <summary>Starts from what an environment's definitions declare.</summary>
    public static RunValues DeclaredBy(IResourceNodeSource environment)
    {
        RunValues values = new();
        foreach (ResourceNode node in environment.Nodes)
            values.Publish(node.Kind, node.Identifier, [.. node.DeclaredValues.Select(pair => (pair.Key, pair.Value))]);

        return values;
    }

    /// <summary>Adds values to a resource, replacing any it already holds under the same key - as a published value does.</summary>
    public RunValues Publish(ResourceKind kind, string identifier, params (ValueKey Key, string Value)[] values)
    {
        if (!resources.TryGetValue((kind.Name, identifier), out (ResourceKind Kind, Dictionary<ValueKey, string> Values) resource))
        {
            resource = (kind, []);
            resources[(kind.Name, identifier)] = resource;
        }

        foreach ((ValueKey key, string value) in values)
            resource.Values[key] = value;

        return this;
    }

    public static (ValueKey, string) Host(string valueName, string value) => (new ValueKey(valueName, ResourceVantage.Host), value);

    public static (ValueKey, string) Network(string valueName, string value) => (new ValueKey(valueName, ResourceVantage.Network), value);

    public static (ValueKey, string) Value(string valueName, string value) => (new ValueKey(valueName), value);

    /// <summary>A context holding these values, read through the Azure package's configuration like a run's.</summary>
    public RunContext Context() => RunContext.Detached(ConfigInstance.Create()
        .LoadAzureConfig()
        .AddService(services => services.AddSingleton<IResourceNodeSource>(this))
        .BuildServiceProvider());

    /// <summary>The settings the Functions host of <paramref name="identifier"/> would start with in this run.</summary>
    public Dictionary<string, string> FunctionAppSettings(DockerAzureEnvironment environment, string identifier)
    {
        try
        {
            return (Dictionary<string, string>)typeof(DockerAzureEnvironment).Assembly
                .GetType("TestFramework.Container.Azure.Components.FunctionAppEnvComponent")!
                .GetMethod("BuildAppSettings", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [environment, Context(), environment.GetRequiredFunctionAppDescriptor(new FunctionAppIdentifier(identifier)), null])!;
        }
        catch (TargetInvocationException invocation) when (invocation.InnerException is not null)
        {
            throw invocation.InnerException;
        }
    }
}
