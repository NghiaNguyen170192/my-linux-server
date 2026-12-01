using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace HelloFunc;

public class Functions
{
    // Kubernetes probes call this. Anonymous on purpose: it returns no data.
    // Keep a function like this in every app that runs on the cluster.
    [Function("Health")]
    public IActionResult Health(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "health")] HttpRequest req)
        => new OkObjectResult(new { status = "ok" });

    [Function("Hello")]
    public IActionResult Hello(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "hello")] HttpRequest req)
        => new OkObjectResult(new
        {
            message = $"Hello, {req.Query["name"].FirstOrDefault() ?? "world"}",
            version = Environment.GetEnvironmentVariable("APP_VERSION") ?? "dev",
            host = Environment.MachineName,
        });
}
