using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TestFramework.Azure.Configuration.SpecificConfigs;
using Xunit;
using Xunit.Abstractions;

namespace TestFramework.Container.Azure.Tests.ResourceStandard;

/// <summary>
/// Holds Container.Azure to <see cref="ContainerResourceContract"/>. A rule fails on a violation that is not a
/// listed gap, and on a listed gap that is no longer a violation.
/// </summary>
public class ContainerResourceStandardTests(ITestOutputHelper output)
{
    private static readonly Assembly Package = typeof(DockerAzureDefinition).Assembly;

    [Fact]
    public void EveryKindHasADockerDefinition() => AssertOnlyListedGaps(Definitions());

    [Fact]
    public void AFunctionAppCanBeBoundToEveryDataAndMessagingKind() => AssertOnlyListedGaps(Bindings());

    [Fact]
    public void EveryUnitADefinitionNamesCanBeHandedToTheApp() => AssertOnlyListedGaps(UnitSettings());

    [Fact]
    public void EveryDefinitionDeclarationHasAConfigurationProperty() => AssertOnlyListedGaps(ConfigurationMirrors());

    [Fact]
    public void EveryListedGapIsStillOpen()
    {
        // A gap that was fixed - or whose rule was reworded - would otherwise sit in the list forever, matched by
        // nothing. Remove the entry in the change that closes it.
        HashSet<string> all = [.. Definitions(), .. Bindings(), .. UnitSettings(), .. ConfigurationMirrors()];

        Assert.Empty(ContainerResourceStandardGaps.Open.Keys.Where(gap => !all.Contains(gap)));
    }

    private static IEnumerable<string> Definitions()
    {
        foreach (ContainerResourceKind kind in ContainerResourceContract.Kinds.Where(kind => !ContainerResourceContract.NoDefinition.ContainsKey(kind.Kind)))
        {
            if (Definition(kind) is null)
                yield return $"{kind}: Docker{kind.Stem}Definition is missing";
        }
    }

    private static IEnumerable<string> Bindings()
    {
        MethodInfo[] uses = typeof(DockerFunctionAppBuilder).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => method.Name.StartsWith("Use", StringComparison.Ordinal)).ToArray();

        foreach (ContainerResourceKind kind in ContainerResourceContract.Kinds.Where(kind => kind.Bindable))
        {
            Type? definition = Definition(kind);
            bool bound = uses.Any(method => method.Name.StartsWith($"Use{kind.Stem}", StringComparison.Ordinal)
                && method.IsGenericMethodDefinition
                && method.GetGenericArguments()[0].GetGenericParameterConstraints().Contains(definition));

            if (!bound)
                yield return $"{kind}: DockerFunctionAppBuilder.Use{kind.Stem}<T> is missing";
        }

        foreach (MethodInfo use in uses.Where(method => !ContainerResourceContract.NotKindBindings.ContainsKey(method.Name)
            && !ContainerResourceContract.Kinds.Any(kind => kind.Bindable && method.Name.StartsWith($"Use{kind.Stem}", StringComparison.Ordinal))))
            yield return $"DockerFunctionAppBuilder.{use.Name} binds no kind of the contract";
    }

    private static IEnumerable<string> UnitSettings()
    {
        foreach (ContainerResourceKind kind in ContainerResourceContract.Kinds.Where(kind => kind.Bindable))
        {
            Type? definition = Definition(kind);
            Type[] bindings = [.. Package.GetExportedTypes().Where(type => type.Name.StartsWith($"FunctionApp{kind.Stem}", StringComparison.Ordinal) && type.Name.EndsWith("Binding", StringComparison.Ordinal))];
            if (definition is null || bindings.Length == 0)
                continue;

            foreach (string unit in Declarations(definition).Where(name => name.EndsWith("Name", StringComparison.Ordinal)))
            {
                foreach (Type binding in bindings.Where(binding => binding.GetProperty($"{unit}SettingName") is null))
                    yield return $"{binding.Name}: {unit}SettingName is missing, so the app cannot be told the {unit} the definition declares";
            }
        }
    }

    private static IEnumerable<string> ConfigurationMirrors()
    {
        foreach (ContainerResourceKind kind in ContainerResourceContract.Kinds)
        {
            Type? definition = Definition(kind);
            Type? config = typeof(StorageAccountConfig).Assembly.GetType($"{typeof(StorageAccountConfig).Namespace}.{kind.Stem}Config");
            if (definition is null || config is null)
                continue;

            foreach (string declared in Declarations(definition).Where(name => !ContainerResourceContract.ContainerOnlyMembers.ContainsKey(name)))
            {
                if (config.GetProperty(declared) is null)
                    yield return $"Docker{kind.Stem}Definition.{declared}: {config.Name} has no property it configures";
            }
        }
    }

    private static Type? Definition(ContainerResourceKind kind) => Package.GetType($"{typeof(DockerAzureDefinition).Namespace}.Docker{kind.Stem}Definition");

    /// <summary>The members a definition lets its author declare: public or protected, virtual or abstract.</summary>
    private static IEnumerable<string> Declarations(Type definition) =>
        definition.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(property => property.GetMethod is { IsVirtual: true } getter && (getter.IsPublic || getter.IsFamily))
            .Select(property => property.Name)
            .Order(StringComparer.Ordinal);

    private void AssertOnlyListedGaps(IEnumerable<string> violations)
    {
        string[] found = [.. violations];
        foreach (string violation in found)
            output.WriteLine(ContainerResourceStandardGaps.Open.TryGetValue(violation, out string? step) ? $"  gap ({step}): {violation}" : $"  NEW: {violation}");

        string[] unexpected = [.. found.Where(violation => !ContainerResourceStandardGaps.Open.ContainsKey(violation))];
        Assert.True(unexpected.Length == 0,
            "Violations of the resource standard that are not listed gaps. Fix them, or - if the contract is wrong - change the contract:"
            + Environment.NewLine + string.Join(Environment.NewLine, unexpected));
    }
}
