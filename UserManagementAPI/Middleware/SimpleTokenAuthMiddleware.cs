using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace UserManagementAPI.Middleware;

public sealed class SimpleTokenAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<SimpleTokenAuthMiddleware> _logger;
    private readonly string _expectedToken;

    public SimpleTokenAuthMiddleware(RequestDelegate next, ILogger<SimpleTokenAuthMiddleware> logger, IConfiguration config)
    {
        _next = next;
        _logger = logger;
        _expectedToken = config["Auth:Token"] ?? "DEV_TOKEN_CHANGE_ME";
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Allow Swagger without auth (common in dev). Remove if you want to lock it down too.
        if (context.Request.Path.StartsWithSegments("/swagger"))
        {
            await _next(context);
            return;
        }

        // Expect header: Authorization: Bearer <token>
        if (!context.Request.Headers.TryGetValue("Authorization", out var authHeaderValues))
        {
            await Reject(context, "Missing Authorization header.");
            return;
        }

        var authHeader = authHeaderValues.FirstOrDefault() ?? "";
        const string prefix = "Bearer ";

        if (!authHeader.StartsWith(prefix))
        {
            await Reject(context, "Invalid Authorization scheme.");
            return;
        }

        var token = authHeader.Substring(prefix.Length).Trim();
        if (string.IsNullOrWhiteSpace(token) || token != _expectedToken)
        {
            await Reject(context, "Invalid token.");
            return;
        }

        await _next(context);
    }

    private async Task Reject(HttpContext context, string reason)
    {
        _logger.LogWarning("Unauthorized request: {Reason} for {Method} {Path}",
            reason, context.Request.Method, context.Request.Path);

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "application/json";

        var payload = new { error = "Unauthorized." };
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
}
