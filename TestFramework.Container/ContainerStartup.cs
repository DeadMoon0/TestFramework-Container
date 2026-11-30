using System;
using System.Threading;
using System.Threading.Tasks;
using DotNet.Testcontainers.Containers;
using TestFramework.Core.Logging;

namespace TestFramework.Container;

/// <summary>
/// Builds and starts one container, and takes it away again if it cannot be handed to its owner.
/// </summary>
/// <remarks>
/// <para>
/// An environment component tears down only what it returned. A container that started and then failed
/// on the way to being returned - its readiness probe timed out, a guard refused its address, its schema
/// did not apply - belongs to nobody: the component threw, so the framework has nothing to tear down, and
/// the container keeps running until the test host exits, or for good wherever the reaper is switched off.
/// So everything between building a container and handing it over runs through here, start included: a
/// start that fails halfway can still leave a created container behind. What was started is removed before
/// the original failure is rethrown; a failure to remove it is logged, never thrown in its place.
/// </para>
/// <para>
/// The start is made here rather than by the caller because one failure of it is worth a second container.
/// Docker draws a published port it assigns from the same range the operating system hands out as source
/// ports for outbound connections, and when a socket on the host - open, or waiting in TIME_WAIT - already
/// holds the port it drew, the start fails with <c>bind: address already in use</c>. Docker never retries,
/// and starting the same container again leaves it running without its published port. A new container gets
/// the allocator's next port, so the failed one is removed and the container is built and started again, up
/// to <see cref="MaxStartAttempts"/> times and never past the caller's token.
/// </para>
/// <para>
/// Only that collision is retried, and only on a port Docker assigned, which is read from the failed
/// container's own creation request. A collision on a port the caller asked for by number is a configuration
/// error and propagates unchanged, like every other failure. Free ports are not probed beforehand: the
/// gap between the probe and the bind is the same window the collision happens in.
/// </para>
/// <para>
/// Publishing on <c>127.0.0.1</c> (see <see cref="ContainerPortBinding"/>) makes the collision rarer, not
/// impossible. A listener on loopback no longer meets the source ports of connections to other machines,
/// which leave from the machine's own address; it still meets every loopback connection, and the test's own
/// traffic to published ports is exactly that. The lasting fix is host configuration this package cannot
/// own: a range for Docker's published ports that the ephemeral range does not overlap.
/// </para>
/// </remarks>
public static class ContainerStartup
{
    /// <summary>
    /// How many containers are built and started before a run of collisions is given up on.
    /// </summary>
    public const int MaxStartAttempts = 5;

    /// <summary>
    /// Builds a container, starts it, runs <paramref name="whenStarted"/>, and removes the container when anything throws.
    /// </summary>
    /// <typeparam name="TContainer">The container the builder produces.</typeparam>
    /// <typeparam name="TResult">What the component hands over once the container is usable.</typeparam>
    /// <param name="build">Builds a new container. Called again after a start that collided on an assigned host port.</param>
    /// <param name="logger">Told when a start is made again, and when a container could not be removed.</param>
    /// <param name="whenStarted">Makes the started container usable: readiness, guards, whatever else comes before handing it over. Runs once.</param>
    /// <param name="cancellationToken">The token of the running setup; no container is built or started after it is cancelled.</param>
    /// <returns>What <paramref name="whenStarted"/> returned.</returns>
    /// <exception cref="HostPortCollisionException">Every one of <see cref="MaxStartAttempts"/> starts collided on an assigned host port.</exception>
    public static Task<TResult> BringUpAsync<TContainer, TResult>(
        Func<TContainer> build,
        ScopedLogger? logger,
        Func<TContainer, Task<TResult>> whenStarted,
        CancellationToken cancellationToken)
        where TContainer : IContainer
        => BringUpAsync(build, StartContainerAsync, whenStarted, new DockerContainerStartHost(logger), cancellationToken);

    /// <summary>
    /// Builds a container, starts it the caller's way, runs <paramref name="whenStarted"/>, and removes the container when anything throws.
    /// </summary>
    /// <typeparam name="TContainer">The container the builder produces.</typeparam>
    /// <typeparam name="TResult">What the component hands over once the container is usable.</typeparam>
    /// <param name="build">Builds a new container. Called again after a start that collided on an assigned host port.</param>
    /// <param name="start">
    /// Starts one container: <c>StartAsync</c>, and what the caller does about a start that failed, such as capturing the
    /// container's log and naming the failure. A wrapped bind collision is still recognised. Runs once per attempt.
    /// </param>
    /// <param name="logger">Told when a start is made again, and when a container could not be removed.</param>
    /// <param name="whenStarted">Makes the started container usable: readiness, guards, whatever else comes before handing it over. Runs once.</param>
    /// <param name="cancellationToken">The token of the running setup; no container is built or started after it is cancelled.</param>
    /// <returns>What <paramref name="whenStarted"/> returned.</returns>
    /// <exception cref="HostPortCollisionException">Every one of <see cref="MaxStartAttempts"/> starts collided on an assigned host port.</exception>
    public static Task<TResult> BringUpAsync<TContainer, TResult>(
        Func<TContainer> build,
        Func<TContainer, CancellationToken, Task> start,
        ScopedLogger? logger,
        Func<TContainer, Task<TResult>> whenStarted,
        CancellationToken cancellationToken)
        where TContainer : IContainer
        => BringUpAsync(build, start, whenStarted, new DockerContainerStartHost(logger), cancellationToken);

    internal static Task<TResult> BringUpAsync<TContainer, TResult>(
        Func<TContainer> build,
        Func<TContainer, Task<TResult>> whenStarted,
        IContainerStartHost host,
        CancellationToken cancellationToken)
        where TContainer : IContainer
        => BringUpAsync(build, StartContainerAsync, whenStarted, host, cancellationToken);

    internal static async Task<TResult> BringUpAsync<TContainer, TResult>(
        Func<TContainer> build,
        Func<TContainer, CancellationToken, Task> start,
        Func<TContainer, Task<TResult>> whenStarted,
        IContainerStartHost host,
        CancellationToken cancellationToken)
        where TContainer : IContainer
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(whenStarted);

        TContainer container = await StartAsync(build, start, host, cancellationToken).ConfigureAwait(false);
        try
        {
            return await whenStarted(container).ConfigureAwait(false);
        }
        catch
        {
            await host.RemoveAsync(container).ConfigureAwait(false);
            throw;
        }
    }

    private static Task StartContainerAsync<TContainer>(TContainer container, CancellationToken cancellationToken)
        where TContainer : IContainer
        => container.StartAsync(cancellationToken);

    private static async Task<TContainer> StartAsync<TContainer>(
        Func<TContainer> build,
        Func<TContainer, CancellationToken, Task> start,
        IContainerStartHost host,
        CancellationToken cancellationToken)
        where TContainer : IContainer
    {
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TContainer container = build();
            try
            {
                await start(container, cancellationToken).ConfigureAwait(false);
                return container;
            }
            catch (Exception failure)
            {
                (StartFailureKind kind, HostPortCollision? collision) = await ClassifyAsync(container, failure, host, cancellationToken).ConfigureAwait(false);
                await host.RemoveAsync(container).ConfigureAwait(false);

                if (kind != StartFailureKind.CollisionOnAssignedPort || collision is null)
                    throw;

                if (attempt == MaxStartAttempts)
                    throw new HostPortCollisionException(collision, attempt, failure);

                host.ReportRebuild(collision, attempt, MaxStartAttempts);
            }
        }
    }

    private static async Task<(StartFailureKind Kind, HostPortCollision? Collision)> ClassifyAsync(
        IContainer container,
        Exception failure,
        IContainerStartHost host,
        CancellationToken cancellationToken)
    {
        if (HostPortCollision.Find(failure) is not HostPortCollision collision)
            return (StartFailureKind.NotACollision, null);

        // Read before the container is removed: its creation request is the only record of what it asked for.
        string? portBindings = await host.ReadPortBindingsAsync(container, cancellationToken).ConfigureAwait(false);
        StartFailureKind kind = RequestedHostPorts.Parse(portBindings)?.Classify(collision) ?? StartFailureKind.Unclassified;
        return (kind, collision);
    }
}
