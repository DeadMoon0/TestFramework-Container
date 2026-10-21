using System.Collections.Generic;

namespace TestFramework.Container.Azure.Tests.ResourceStandard;

/// <summary>
/// What does not meet <see cref="ContainerResourceContract"/> yet, each line with the step of the plan that closes it.
/// </summary>
/// <remarks>
/// This list only shrinks. A new violation is not added here - it is fixed, or the contract changes. An entry
/// whose violation is gone fails <see cref="ContainerResourceStandardTests.EveryListedGapIsStillOpen"/>, so it is
/// removed in the change that closes it.
/// </remarks>
internal static class ContainerResourceStandardGaps
{
    public static IReadOnlyDictionary<string, string> Open { get; } = new Dictionary<string, string>
    {
        // Step 9 - storage queues removed (the definition's QueueName goes with them)
        ["FunctionAppStorageAccountBinding: QueueNameSettingName is missing, so the app cannot be told the QueueName the definition declares"] = "step 9",
    };
}
