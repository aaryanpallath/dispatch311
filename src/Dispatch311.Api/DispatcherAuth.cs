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
        var expected = config["Dispatch:DispatcherKey"];
        if (string.IsNullOrEmpty(expected) || expected.Length < 16)
            return Results.Problem("dispatcher access is not configured", statusCode: StatusCodes.Status503ServiceUnavailable);
        var given = ctx.HttpContext.Request.Headers[Header].ToString();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected)))
            return Results.Unauthorized();
        return await next(ctx);
    }
}
