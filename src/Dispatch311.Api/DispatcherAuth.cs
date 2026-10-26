using System.Security.Cryptography;
using System.Text;

namespace Dispatch311.Api;

/// <summary>
/// Dispatcher endpoints (queue, details, confirm/reject/unlink/close) require the X-Dispatcher-Key header to match
/// Dispatch:DispatcherKey. With no key configured they refuse every call (fail closed). Public intake stays open.
/// A shared key is the minimum for a demo; a real deployment would use the city's identity provider (OIDC).
/// </summary>
public sealed class DispatcherKeyFilter(IConfiguration config) : IEndpointFilter
{
    public const string Header = "X-Dispatcher-Key";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        if (!Configured(config))
            return Results.Problem("dispatcher access is not configured", statusCode: StatusCodes.Status503ServiceUnavailable);
        if (!IsDispatcher(ctx.HttpContext, config)) return Results.Unauthorized();
        return await next(ctx);
    }

    static bool Configured(IConfiguration config) => config["Dispatch:DispatcherKey"] is { Length: >= 16 };

    /// <summary>True when the request carries the configured dispatcher key (constant-time comparison).</summary>
    public static bool IsDispatcher(HttpContext http, IConfiguration config)
    {
        if (!Configured(config)) return false;
        var given = http.Request.Headers[Header].ToString();
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given),
                                                       Encoding.UTF8.GetBytes(config["Dispatch:DispatcherKey"]!));
    }
}
