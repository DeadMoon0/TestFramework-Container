using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TestFramework.Container;

/// <summary>
/// What a failed container is, as far as the retry is concerned.
/// </summary>
internal enum StartFailureKind
{
    /// <summary>A bind collision, on a container whose requested ports could not be read. Not retried.</summary>
    Unclassified = 0,

    /// <summary>Anything but the bind collision. Not retried.</summary>
    NotACollision,

    /// <summary>A bind collision on a port Docker chose. A new container gets the allocator's next port.</summary>
    CollisionOnAssignedPort,

    /// <summary>A bind collision on a port the container asked for by number. A configuration error, not retried.</summary>
    CollisionOnFixedPort,
}

/// <summary>
/// The host ports a container asked for, read from its own creation request.
/// </summary>
/// <remarks>
/// The daemon's error does not say whether the port it failed on was assigned or asked for, and the builders do
/// not expose what they configured. The container's <c>HostConfig.PortBindings</c> does: an empty or zero host
/// port is Docker's to choose, a number is the caller's. Reading it from the container covers every builder,
/// including one a consumer wrote, without asking anybody to declare their ports a second time.
/// </remarks>
internal sealed class RequestedHostPorts
{
    private readonly IReadOnlyList<HostPortRequest> requests;

    private RequestedHostPorts(IReadOnlyList<HostPortRequest> requests) => this.requests = requests;

    /// <summary>
    /// Reads the output of <c>docker inspect --format "{{json .HostConfig.PortBindings}}"</c>.
    /// </summary>
    /// <returns>The requested ports, or <see langword="null"/> when the text is not that shape.</returns>
    public static RequestedHostPorts? Parse(string? portBindingsJson)
    {
        if (string.IsNullOrWhiteSpace(portBindingsJson))
            return null;

        JToken root;
        try
        {
            root = JToken.Parse(portBindingsJson);
        }
        catch (JsonReaderException)
        {
            return null;
        }

        if (root.Type == JTokenType.Null)
            return new RequestedHostPorts([]);

        if (root is not JObject bindingsByContainerPort)
            return null;

        List<HostPortRequest> requests = [];
        foreach (JProperty containerPort in bindingsByContainerPort.Properties())
        {
            if (containerPort.Value is not JArray bindings)
                continue;

            foreach (JObject binding in bindings.OfType<JObject>())
            {
                // One binding that cannot be read makes the whole answer unreliable: it may be the colliding one.
                if (HostPortRequest.Read(binding.Value<string>("HostPort")) is not HostPortRequest request)
                    return null;

                requests.Add(request);
            }
        }

        return new RequestedHostPorts(requests);
    }

    /// <summary>
    /// Says whether a collision hit a port Docker chose or one the container asked for.
    /// </summary>
    public StartFailureKind Classify(HostPortCollision collision)
    {
        if (requests.Any(request => request.Covers(collision.Port)))
            return StartFailureKind.CollisionOnFixedPort;

        return requests.Any(static request => request.IsAssigned)
            ? StartFailureKind.CollisionOnAssignedPort
            : StartFailureKind.Unclassified;
    }

    /// <summary>
    /// One binding's host port: Docker's to choose, or a number or range the caller named.
    /// </summary>
    private sealed class HostPortRequest
    {
        private static readonly HostPortRequest Assigned = new(0, 0);

        private readonly int low;
        private readonly int high;

        private HostPortRequest(int low, int high)
        {
            this.low = low;
            this.high = high;
        }

        public bool IsAssigned => low == 0 && high == 0;

        public bool Covers(int port) => !IsAssigned && port >= low && port <= high;

        public static HostPortRequest? Read(string? hostPort)
        {
            if (string.IsNullOrEmpty(hostPort))
                return Assigned;

            int dash = hostPort.IndexOf('-');
            string lowText = dash < 0 ? hostPort : hostPort[..dash];
            string highText = dash < 0 ? hostPort : hostPort[(dash + 1)..];
            if (!TryReadPort(lowText, out int low) || !TryReadPort(highText, out int high) || high < low)
                return null;

            if (low == 0 && high == 0)
                return Assigned;

            // A range starting at zero is not something the daemon accepts, so it is not read as either kind.
            return low == 0 ? null : new HostPortRequest(low, high);
        }

        private static bool TryReadPort(string text, out int port)
            => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port <= 65535;
    }
}
