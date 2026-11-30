using System;
using System.Globalization;
using TestFramework.Core.Exceptions;

namespace TestFramework.Container;

/// <summary>
/// Thrown when every start of a container collided on a host port Docker assigned to it.
/// </summary>
/// <remarks>
/// Docker draws assigned host ports from the range the operating system also hands out as source ports for
/// outbound connections, so a socket on the host - open, or waiting in TIME_WAIT - can already hold the port
/// the daemon picks. Each attempt gets a new container and the allocator's next port; this is what is left
/// when none of them got through. The inner exception is the daemon's error for the last attempt.
/// </remarks>
public sealed class HostPortCollisionException : TimelineFrameworkException
{
    internal HostPortCollisionException(HostPortCollision lastCollision, int attempts, Exception lastFailure)
        : base(
            $"The container could not be started: each of its {attempts.ToString(CultureInfo.InvariantCulture)} starts collided with a socket on the host that already held the port Docker assigned, the last one on {lastCollision.Endpoint}.",
            [
                "Look at what holds the port on the Docker host: 'ss -tanp' on Linux, 'netstat -ano' on Windows.",
                "Docker and outbound connections share the operating system's ephemeral port range; a host where they keep meeting needs the two ranges apart.",
            ],
            [],
            lastFailure)
    {
        this.Address = lastCollision.Address;
        this.Port = lastCollision.Port;
        this.Attempts = attempts;
    }

    /// <summary>
    /// The host address of the last collision, as the daemon wrote it.
    /// </summary>
    public string Address { get; }

    /// <summary>
    /// The host port of the last collision.
    /// </summary>
    public int Port { get; }

    /// <summary>
    /// How many containers were built and started before giving up.
    /// </summary>
    public int Attempts { get; }
}
