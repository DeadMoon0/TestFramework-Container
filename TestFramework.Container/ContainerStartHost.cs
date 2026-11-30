using System;
using System.Threading;
using System.Threading.Tasks;
using DotNet.Testcontainers.Containers;
using TestFramework.Core.Logging;

namespace TestFramework.Container;

/// <summary>
/// Everything a container start does outside the start itself: asking the daemon, removing, telling the run.
/// </summary>
/// <remarks>
/// Kept apart so the decision to build a container again is made by code that only reads what it is given.
/// </remarks>
internal interface IContainerStartHost
{
    /// <summary>
    /// The container's <c>HostConfig.PortBindings</c> as the daemon reports it.
    /// </summary>
    /// <returns>The JSON, or <see langword="null"/> when the daemon could not say.</returns>
    Task<string?> ReadPortBindingsAsync(IContainer container, CancellationToken cancellationToken);

    /// <summary>
    /// Removes a container that will not be handed over. Never throws.
    /// </summary>
    Task RemoveAsync(IContainer container);

    /// <summary>
    /// Says that a start collided and is about to be made again with a new container.
    /// </summary>
    void ReportRebuild(HostPortCollision collision, int attempt, int maxAttempts);
}

/// <summary>
/// The start host that talks to the Docker daemon on this machine.
/// </summary>
internal sealed class DockerContainerStartHost(ScopedLogger? logger) : IContainerStartHost
{
    private static readonly TimeSpan InspectTimeout = TimeSpan.FromSeconds(30);

    public async Task<string?> ReadPortBindingsAsync(IContainer container, CancellationToken cancellationToken)
    {
        // Not knowing is an answer here: the original failure then stands as it is. So nothing this asks is
        // allowed to replace it, cancellation included - the start's own token surfaces that on its own.
        try
        {
            ContainerDockerCommands.CommandResult result = await ContainerDockerCommands
                .RunAsync($"inspect --format \"{{{{json .HostConfig.PortBindings}}}}\" {container.Id}", InspectTimeout, CancellationToken.None)
                .ConfigureAwait(false);

            return result.ExitCode == 0 ? result.StandardOutput.Trim() : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger?.LogWarning("The ports container '{0}' asked for could not be read, so its start failure is not retried: {1}", SafeId(container), exception.Message);
            return null;
        }
    }

    public Task RemoveAsync(IContainer container) => ContainerRemoval.RemoveAfterFailureAsync(container, logger);

    public void ReportRebuild(HostPortCollision collision, int attempt, int maxAttempts)
        => logger?.LogWarning(
            "Container start attempt {0} of {1} failed: a socket on the host already held {2}, the port Docker assigned. Removing the container and building it again.",
            attempt,
            maxAttempts,
            collision.Endpoint);

    private static string SafeId(IContainer container)
    {
        try
        {
            return container.Id;
        }
        catch (InvalidOperationException)
        {
            return "(not created)";
        }
    }
}
