using System.Text;
using Newtonsoft.Json;
using TestFramework.Core.Exceptions;

namespace TestFramework.Container.Azure;

/// <summary>
/// The keys a Functions host container starts with, and the run calls it with.
/// </summary>
/// <remarks>
/// <para>
/// One value for both sides. The container is started with these keys, and the same keys are published to the run
/// as the Function App's <c>Code</c> and <c>AdminCode</c>, so a test calls a function-level endpoint with the key the
/// host actually holds. Before, the host generated keys of its own that nothing could read, and the run sent a
/// placeholder: every endpoint above anonymous answered 401.
/// </para>
/// <para>
/// These are keys for a container on the local machine, not credentials anything else accepts.
/// </para>
/// </remarks>
internal sealed class FunctionAppKeys
{
    private FunctionAppKeys(string code, string adminCode)
    {
        Code = code;
        AdminCode = adminCode;
    }

    /// <summary>The host-level function key, which every function-level endpoint accepts.</summary>
    public string Code { get; }

    /// <summary>The host's master key, which admin calls use and which every function also accepts.</summary>
    public string AdminCode { get; }

    /// <summary>
    /// Fixed keys named after the Function App, readable in the container's own secrets file when something needs
    /// looking at by hand.
    /// </summary>
    public static string DefaultCode(string identifier) => $"testframework-{identifier}-function-key";

    /// <inheritdoc cref="DefaultCode"/>
    public static string DefaultAdminCode(string identifier) => $"testframework-{identifier}-master-key";

    /// <summary>
    /// The keys, refused when one of them is empty: a container started with an empty key could not be called.
    /// </summary>
    public static FunctionAppKeys Declared(string identifier, string? code, string? adminCode)
    {
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(adminCode))
        {
            throw new FrameworkConfigurationException($"Function App '{identifier}' declares an empty key, so its container could not be called.")
            {
                RecoverySteps = ["Return a value from Code and AdminCode, or leave them at their defaults."],
            };
        }

        return new FunctionAppKeys(code, adminCode);
    }

    /// <summary>
    /// The host secrets file the container starts with, in the shape the Functions host reads with
    /// <c>AzureWebJobsSecretStorageType=files</c>.
    /// </summary>
    public byte[] ToHostSecretsFile(string identifier) => Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
    {
        masterKey = new { name = "master", value = AdminCode, encrypted = false },
        functionKeys = new[] { new { name = "default", value = Code, encrypted = false } },
        systemKeys = new object[0],
        hostName = (string?)null,
        instanceId = identifier,
        source = "runtime",
        decryptionKeyId = "",
    }));
}
