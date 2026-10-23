using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace TestFramework.Container.Azure.FunctionApp;

// Function-level, so the host refuses any call that does not carry one of its keys.
public sealed class LocalFunctionAppKeyedFunction
{
    [Function("KeyedHttp")]
    public IActionResult Run(
        [HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequest request)
    {
        return new OkObjectResult("Keyed function executed.");
    }
}
