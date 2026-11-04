using System;
using System.Collections.Generic;
using TestFramework.Core.Environment;
using TestFramework.Core.Environment.Graph;

namespace TestFramework.Container.Azure;

internal sealed record FunctionAppDefinitionDescriptor(
    Type DefinitionType,
    DockerFunctionAppRegistration Registration,
    IReadOnlyCollection<ServiceBusTopologySource> ServiceBusTopologySources,
    IReadOnlyCollection<ComponentDependency> Dependencies,
    IReadOnlyCollection<FunctionAppResourceBinding> ResourceBindings)
{
    /// <summary>The app's own settings, mapped onto the environment's resources, or <see langword="null"/> for none.</summary>
    public AppConfigBinding? AppConfig { get; init; }
}
