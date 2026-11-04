using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;

namespace TestFramework.Container.Azure.FunctionApp;

// Answers with one of the app's settings as the app reads it, so a test can see what the container was handed.
// Function-level, because the settings carry connection strings.
public sealed class LocalFunctionAppSettingFunction(IConfiguration configuration)
{
    [Function("Setting")]
    public IActionResult Run(
        [HttpTrigger(AuthorizationLevel.Function, "get")] HttpRequest request)
    {
        string? key = request.Query["key"];
        if (string.IsNullOrWhiteSpace(key))
            return new BadRequestObjectResult("Name the setting with ?key=.");

        return configuration[key] is { } value ? new OkObjectResult(value) : new NotFoundResult();
    }
}
