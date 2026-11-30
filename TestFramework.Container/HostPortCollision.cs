using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TestFramework.Container;

/// <summary>
/// The host address a container could not publish on because a socket on the host already held it.
/// </summary>
/// <remarks>
/// Read from the daemon's own error text, the only place it is stated. The same collision reads differently by
/// host: <c>address already in use</c> on Linux, and Windows' own wording for the same error code when Docker
/// Desktop binds the port on a Windows host. Only that collision counts:
/// <c>port is already allocated</c> means another container holds the port, which an assigned port can never
/// run into, and the Windows access-permission refusal is a reserved range rather than a socket in the way.
/// </remarks>
internal sealed record HostPortCollision(string Address, int Port)
{
    private static readonly Regex Pattern = new(
        @"listen tcp[46]? (?<address>\[[^\]]+\]|[^\s:\[\]]+):(?<port>\d{1,5}): bind: (?:address already in use|Only one usage of each socket address \(protocol/network address/port\) is normally permitted)",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// The address and port as the daemon wrote them.
    /// </summary>
    public string Endpoint => $"{Address}:{Port.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Finds the bind collision in a start failure, however deeply the client library wrapped it.
    /// </summary>
    /// <returns>The collision, or <see langword="null"/> when the failure is something else.</returns>
    public static HostPortCollision? Find(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        Stack<Exception> pending = new();
        pending.Push(failure);
        while (pending.Count > 0)
        {
            Exception current = pending.Pop();
            Match match = Pattern.Match(current.Message);
            if (match.Success && int.TryParse(match.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int port))
                return new HostPortCollision(match.Groups["address"].Value, port);

            if (current is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                    pending.Push(inner);
            }
            else if (current.InnerException is not null)
            {
                pending.Push(current.InnerException);
            }
        }

        return null;
    }
}
