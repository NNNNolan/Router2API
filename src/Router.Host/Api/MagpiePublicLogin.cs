using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Router.Host.Plugins;

namespace Router.Host.Api;

internal static class MagpiePublicLoginEndpoints
{
    internal const string RateLimitPolicy = "magpie-public-login";

    internal static void AddRateLimiter(IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(RateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 30,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));
        });
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/magpie/login/providers", ProvidersAsync);
        app.MapPost("/api/magpie/login/{id}", LoginAsync)
            .RequireRateLimiting(RateLimitPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(65536));
    }

    internal static async Task<IResult> ProvidersAsync(HttpContext context, PluginCatalog catalog, CancellationToken token)
    {
        PreparePublicResponse(context);
        return await PluginReleaseEndpoints.Execute(() => catalog.MagpiePublicProvidersAsync(token));
    }

    internal static async Task<IResult> LoginAsync(HttpContext context, string id, MagpieLogin request,
        PluginCatalog catalog, MagpieLoginSessionScope sessions, CancellationToken token)
    {
        PreparePublicResponse(context);
        if (!HasValidOrigin(context))
            return Results.Json(new { error = "origin validation failed" }, statusCode: StatusCodes.Status403Forbidden);
        if (!PluginCatalog.SafePluginKey(id))
            return Results.BadRequest(new { error = "非法的插件标识。" });
        var provider = request.Provider?.Trim();
        if (string.IsNullOrWhiteSpace(provider) || provider.Length > 100)
            return Results.BadRequest(new { error = "请选择 Magpie 登录平台。" });

        return await PluginReleaseEndpoints.Execute(async () =>
        {
            return await catalog.MagpieLoginAsync(id, request, token,
                new MagpieLoginScope(provider, AccountId: null, Sessions: sessions));
        });
    }

    private static void PreparePublicResponse(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers.XContentTypeOptions = "nosniff";
    }

    private static bool HasValidOrigin(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (string.IsNullOrWhiteSpace(origin)) return true;
        var expected = $"{context.Request.Scheme}://{context.Request.Host}";
        return string.Equals(origin.TrimEnd('/'), expected.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }
}
