using System.Buffers;
using Microsoft.AspNetCore.Http.Features;
using Router.Contracts.Host;
using Router.Host.Plugins;

namespace Router.Host.Api;

/// <summary>把 Magpie 页面的本地 HTTP 服务经会话令牌代理到浏览器当前页面。</summary>
internal static class MagpiePageService
{
    private const string RoutePrefix = "/api/magpie/page-service/";

    internal static async Task ProxyAsync(HttpContext context, string token, string? path, IPluginCatalog catalog,
        DashboardProxyGrants grants, IHttpClientFactory clients, CancellationToken cancellationToken)
    {
        PrepareResponse(context);
        if (!MagpieDashboard.IsProxyMethod(context.Request.Method))
        {
            context.Response.Headers.Allow = "GET, HEAD, POST, PUT, PATCH, DELETE, OPTIONS";
            await MagpieDashboard.WriteProxyErrorAsync(context, StatusCodes.Status405MethodNotAllowed, "不允许的请求方法");
            return;
        }
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && !string.Equals(origin, "null", StringComparison.Ordinal))
        {
            await MagpieDashboard.WriteProxyErrorAsync(context, StatusCodes.Status403Forbidden, "页面服务不允许该来源");
            return;
        }

        var grant = grants.Resolve(token);
        if (grant is null || grant.ServicePort is not int servicePort)
        {
            await MagpieDashboard.WriteProxyErrorAsync(context, StatusCodes.Status401Unauthorized, "页面服务会话已失效，请重新打开");
            return;
        }
        if (catalog is not PluginCatalog host || host.GetMagpiePage(grant.PluginKey) is not { ServicePort: int currentPort } ||
            currentPort != servicePort)
        {
            await MagpieDashboard.WriteProxyErrorAsync(context, StatusCodes.Status404NotFound, "插件未启用或页面服务不可用");
            return;
        }
        if (context.Connection.LocalPort is > 0 && context.Connection.LocalPort == servicePort)
        {
            await MagpieDashboard.WriteProxyErrorAsync(context, StatusCodes.Status403Forbidden, "页面服务不能指向宿主自身端口");
            return;
        }
        if (HttpMethods.IsGet(context.Request.Method) && (string.IsNullOrEmpty(path) || path == "/"))
            await host.WarmMagpiePageAsync(grant.PluginKey, cancellationToken);

        var root = new Uri($"http://127.0.0.1:{servicePort}/", UriKind.Absolute);
        if (!MagpieDashboard.TryProxyTarget(root, path, context.Request.QueryString, out var target))
        {
            await MagpieDashboard.WriteProxyErrorAsync(context, StatusCodes.Status400BadRequest, "非法的页面服务路径");
            return;
        }
        if (HttpMethods.IsOptions(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var method = new HttpMethod(context.Request.Method);
        StreamContent? content = null;
        var hasBody = !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
            (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody
                ?? (context.Request.ContentLength is > 0));
        if (hasBody)
        {
            content = new StreamContent(context.Request.Body);
            if (context.Request.ContentLength is { } length) content.Headers.ContentLength = length;
        }
        using var request = new HttpRequestMessage(method, target) { Content = content };
        foreach (var header in context.Request.Headers)
        {
            if (header.Value.Count == 0 ||
                MagpieDashboard.ShouldSkipRequestHeader(header.Key, keepOriginAndAuthorization: true)) continue;
            var values = header.Value.Where(value => value is not null).ToArray();
            if (values.Length == 0) continue;
            if (header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                content?.Headers.TryAddWithoutValidation(header.Key, values);
            else
                request.Headers.TryAddWithoutValidation(header.Key, values);
        }

        var prefix = RoutePrefix + Uri.EscapeDataString(token) + "/";
        using var client = clients.CreateClient("MagpieDashboardProxy");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            MagpieDashboard.CopyProxyResponseHeaders(response, context.Response.Headers);
            context.Response.StatusCode = (int)response.StatusCode;
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (response.Headers.Location is { } location)
                    context.Response.Headers.Location = RewriteLocation(location, root, prefix, new Uri(target));
                await context.Response.StartAsync(cancellationToken);
                return;
            }
            if (HttpMethods.IsHead(context.Request.Method) ||
                context.Response.StatusCode is StatusCodes.Status204NoContent or StatusCodes.Status205ResetContent or StatusCodes.Status304NotModified)
            {
                await context.Response.StartAsync(cancellationToken);
                return;
            }
            if (HttpMethods.IsGet(context.Request.Method) &&
                await MagpieDashboard.RewriteProxyResponseAsync(response, prefix, cancellationToken) is { } rewritten)
            {
                context.Response.ContentLength = rewritten.Length;
                await context.Response.Body.WriteAsync(rewritten, cancellationToken);
                return;
            }

            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await context.Response.StartAsync(cancellationToken);
            var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                await using var upstream = await response.Content.ReadAsStreamAsync(cancellationToken);
                while (true)
                {
                    var read = await upstream.ReadAsync(buffer.AsMemory(), cancellationToken);
                    if (read == 0) break;
                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    await context.Response.Body.FlushAsync(cancellationToken);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            if (!context.Response.HasStarted)
                await MagpieDashboard.WriteProxyErrorAsync(context, StatusCodes.Status504GatewayTimeout, "页面服务响应超时", retryable: true);
            else context.Abort();
        }
        catch (HttpRequestException exception) when (exception.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            if (!context.Response.HasStarted && HttpMethods.IsGet(context.Request.Method) && WantsDocument(context, path))
                await WriteRetryPageAsync(context, cancellationToken);
            else if (!context.Response.HasStarted)
                await MagpieDashboard.WriteProxyErrorAsync(context, StatusCodes.Status502BadGateway, "页面服务尚未就绪，请稍后重试", retryable: true);
            else context.Abort();
        }
        catch (HttpRequestException)
        {
            if (!context.Response.HasStarted)
                await MagpieDashboard.WriteProxyErrorAsync(context, StatusCodes.Status502BadGateway, "无法读取页面服务响应");
            else context.Abort();
        }
    }

    private static void PrepareResponse(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.ContentSecurityPolicy = "sandbox allow-scripts; frame-ancestors 'self'";
        headers["Cross-Origin-Resource-Policy"] = "cross-origin";
        headers["X-Accel-Buffering"] = "no";
        headers.AccessControlAllowOrigin = "*";
        headers.AccessControlExposeHeaders = "Content-Disposition";
        headers.AccessControlAllowMethods = "GET, HEAD, POST, PUT, PATCH, DELETE, OPTIONS";
        var requested = context.Request.Headers["Access-Control-Request-Headers"].ToString();
        headers.AccessControlAllowHeaders = !string.IsNullOrWhiteSpace(requested) && !requested.Any(ch => ch is '\r' or '\n')
            ? requested : "Content-Type, X-Magpie-Chat-Token";
        if (context.Request.Headers["Access-Control-Request-Private-Network"] == "true")
            headers["Access-Control-Allow-Private-Network"] = "true";
    }

    private static bool WantsDocument(HttpContext context, string? path)
        => string.IsNullOrEmpty(path) || path == "/" ||
           context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);

    private static async Task WriteRetryPageAsync(HttpContext context, CancellationToken token)
    {
        context.Response.StatusCode = StatusCodes.Status502BadGateway;
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(
            """<!doctype html><html><head><meta charset="utf-8"><meta http-equiv="refresh" content="2"><title>页面服务启动中</title></head><body><p>页面服务正在启动，2 秒后自动重试…</p></body></html>""",
            token);
    }

    private static string RewriteLocation(Uri location, Uri serviceRoot, string prefix, Uri requestTarget)
    {
        Uri resolved;
        if (location.IsAbsoluteUri)
        {
            if (!IsServiceAddress(location, serviceRoot)) return location.OriginalString;
            resolved = location;
        }
        else if (location.OriginalString.StartsWith('/') &&
                 !location.OriginalString.StartsWith("//", StringComparison.Ordinal))
        {
            return prefix + location.OriginalString[1..];
        }
        else
        {
            resolved = new Uri(requestTarget, location);
            if (!IsServiceAddress(resolved, serviceRoot)) return resolved.AbsoluteUri;
        }
        var path = resolved.AbsolutePath.TrimStart('/');
        return prefix + path + resolved.Query + resolved.Fragment;
    }

    private static bool IsServiceAddress(Uri candidate, Uri serviceRoot)
        => candidate.Scheme == Uri.UriSchemeHttp && candidate.Port == serviceRoot.Port &&
           candidate.Host is "127.0.0.1" or "localhost" or "::1";
}
