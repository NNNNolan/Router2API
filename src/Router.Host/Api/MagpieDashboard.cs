using System.Buffers;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http.Features;
using Router.Contracts.Host;
using Router.Host.Configuration;
using Router.Host.Plugins.Magpie;
using Router.Host.Plugins;
using Router.Host.Security;
using Router.Host.Services;

namespace Router.Host.Api;

internal static class MagpieDashboard
{
    private const int MaxRewritableResponseBytes = 2 * 1024 * 1024;
    private static readonly Regex RootHtmlAttribute = new(
        """(?<![-\w])(?<head>(?:src|href|action|poster|formaction)\s*=\s*)(?<quote>["'])(?<url>/(?!/)[^"']*)\k<quote>""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CssRootUrl = new(
        """url\(\s*(?<quote>["']?)(?<url>/(?!/)[^)"']*)\k<quote>""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CssRootImport = new(
        """(?<![-\w])@import\s+(?<quote>["'])(?<url>/(?!/)[^"']*)\k<quote>""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HtmlHead = new(
        """<head\b[^>]*>""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HtmlMetaCharset = new(
        """<meta\b[^>]*\bcharset\s*=\s*["']?[^"'\s>]+["']?[^>]*>""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const string ProxyShimTemplate = """
        <script>(()=>{
          const prefix = __ROUTER2API_PROXY_PREFIX__;
          const rewrite = value => {
            if (typeof value !== "string" || !value.startsWith("/") || value.startsWith("//") || value.startsWith(prefix)) return value;
            return prefix + value.slice(1);
          };
          const originalFetch = window.fetch;
          if (originalFetch) window.fetch = function(input, init) {
            if (input instanceof URL && input.host === location.host) {
              const path = rewrite(input.pathname);
              if (path !== input.pathname) input = new URL(path + input.search + input.hash, location.href);
            } else {
              input = rewrite(input);
            }
            return originalFetch.call(this, input, init);
          };
          const originalOpen = XMLHttpRequest.prototype.open;
          XMLHttpRequest.prototype.open = function(method, url, ...rest) {
            return originalOpen.call(this, method, rewrite(url), ...rest);
          };
        })();</script>
        """;

    internal sealed record Edit(string? Address, string Revision, bool? Monitoring = null);

    internal static IResult List(HttpContext context, IPluginCatalog catalog, IConfiguration configuration, [FromServices] DashboardMonitor monitor)
    {
        if (context.Items[typeof(AdminPrincipal)] is not AdminPrincipal) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var host = catalog as PluginCatalog;
        var active = catalog.All.Where(p => host?.GetMagpiePage(p.PluginKey) is { HasDashboard: true })
            .ToDictionary(p => p.PluginKey, p => p.MainPageTitle ?? p.Name, StringComparer.OrdinalIgnoreCase);
        var configured = configuration.GetSection(DashboardSettings.Section).GetChildren()
            .Where(item => !string.IsNullOrWhiteSpace(item.Value));
        var monitored = configuration.GetSection(DashboardSettings.MonitoringSection).GetChildren()
            .Where(item => DashboardSettings.Monitoring(configuration, item.Key));
        var saved = configured.Concat(monitored).Select(item => item.Key.ToLowerInvariant())
            .Where(key => PluginCatalog.SafePluginKey(key) &&
                (active.ContainsKey(key) || host?.GetMagpiePage(key) is { HasDashboard: true }));
        return Results.Ok(active.Keys.Union(saved, StringComparer.OrdinalIgnoreCase).Select(key =>
        {
            var address = DashboardSettings.Destination(configuration, key);
            var invalid = address is not null && DashboardSettings.Parse(address) is null;
            var monitoring = DashboardSettings.Monitoring(configuration, key);
            return new { pluginKey = key, name = active.GetValueOrDefault(key), address = invalid ? null : address,
                monitoring, observation = monitoring ? monitor.Latest(key) : null,
                invalid, defaultPort = host?.GetMagpiePage(key)?.DefaultPort, revision = DashboardSettings.Revision(address) };
        }).ToArray());
    }

    internal static async Task<IResult> StatusAsync(HttpContext context, string pluginKey, string? revision,
        IPluginCatalog catalog, IConfiguration configuration, [FromServices] DashboardMonitor monitor, CancellationToken cancellationToken)
    {
        if (context.Items[typeof(AdminPrincipal)] is not AdminPrincipal) return Results.Unauthorized();
        if (catalog is not PluginCatalog host || host.GetMagpiePage(pluginKey) is not { HasDashboard: true } page)
            return Results.NotFound(new { error = "独立看板插件未启用" });
        context.Response.Headers.CacheControl = "no-store";
        var address = DashboardSettings.Destination(configuration, pluginKey);
        if (DashboardSettings.Revision(address) != (revision ?? ""))
            return Results.Conflict(new { error = "看板配置已更改，请刷新后重试" });
        if (address is null && page.DefaultPort is null) return Results.BadRequest(new { error = "未配置看板转发" });
        var root = address is null ? null : DashboardSettings.Parse(address);
        if (address is not null && root is null)
            return Results.BadRequest(new { error = "独立看板的服务地址配置无效" });
        var result = await monitor.CheckNowAsync(pluginKey, root, cancellationToken);
        return result is null ? Results.Conflict(new { error = "检查进行中或配置已变更，请稍后重试" }) : Results.Ok(result.Health);
    }

    internal static async Task<IResult> SaveAsync(HttpContext context, string pluginKey, Edit edit,
        IPluginCatalog catalog, IConfiguration configuration, IConfigFileService config, [FromServices] DashboardMonitor monitor,
        CancellationToken cancellationToken)
    {
        if (context.Items[typeof(AdminPrincipal)] is not AdminPrincipal) return Results.Unauthorized();
        if (!PluginCatalog.SafePluginKey(pluginKey)) return Results.NotFound();
        if (edit.Revision is null || (edit.Address is null) == (edit.Monitoring is null))
            return Results.BadRequest(new { error = "请指定配置版本及要修改的地址或监测开关" });
        var address = edit.Address?.Trim();
        var current = DashboardSettings.Destination(configuration, pluginKey);
        if (address is { Length: > 0 } || edit.Monitoring is true)
        {
            if (catalog is not PluginCatalog host || host.GetMagpiePage(pluginKey) is not { HasDashboard: true } page)
                return Results.BadRequest(new { error = "请先启用支持独立看板的插件" });
            var target = address ?? current;
            if (target is null && page.DefaultPort is null) return Results.BadRequest(new { error = "请先配置看板转发" });
            if (target is not null && DashboardSettings.Parse(target) is null)
                return Results.BadRequest(new { error = "请输入完整的 HTTP 或 HTTPS 地址，去掉凭据、查询参数和片段" });
        }
        else if (current is null && !DashboardSettings.Monitoring(configuration, pluginKey) &&
                 (catalog as PluginCatalog)?.GetMagpiePage(pluginKey) is not { HasDashboard: true }) return Results.NotFound();
        try
        {
            await config.SaveAsync(new() { Dashboard = new(pluginKey, address, edit.Revision, edit.Monitoring) }, cancellationToken);
            return List(context, catalog, configuration, monitor);
        }
        catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
    }

    internal static async Task<IResult> ReadAsync(HttpContext context, string pluginKey, string? path,
        IPluginCatalog catalog, IConfiguration configuration, IHttpClientFactory clients, CancellationToken cancellationToken)
    {
        // 关闭全局管理鉴权时中间件不会写入身份，看板仍必须拒绝匿名访问。
        if (context.Items[typeof(AdminPrincipal)] is not AdminPrincipal) return Results.Unauthorized();
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.Headers.Allow = "GET";
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        }
        if (catalog is not PluginCatalog host || host.GetMagpiePage(pluginKey) is not { PageOnly: true, HasDashboard: true } ||
            DashboardSettings.Destination(configuration, pluginKey) is not { } address) return Results.NotFound();
        if (context.Request.Headers.TryGetValue("X-Panel-Revision", out var version) && version != DashboardSettings.Revision(address))
            return Results.Conflict(new { error = "看板地址已更新，正在重新加载" });
        if (DashboardSettings.Parse(address) is not { } root)
            return Results.Json(new { error = "独立看板的服务地址配置无效" }, statusCode: 500);

        if (!TryProxyTarget(root, path, context.Request.QueryString, out var target))
            return Results.BadRequest();

        context.Response.Headers.CacheControl = "no-store";
        using var client = clients.CreateClient("MagpieDashboard");
        try
        {
            using var response = await client.GetAsync(target, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400)
                return Results.Json(new { error = "请配置看板最终地址，转发不跟随重定向" }, statusCode: 502);

            // 第三方 HTML 和脚本只能在独立沙箱中解释，直接访问接口只返回二进制数据。
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = "sandbox; default-src 'none'; frame-ancestors 'none'";
            headers.XContentTypeOptions = "nosniff";
            headers["X-Panel-Media-Type"] = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            context.Response.StatusCode = (int)response.StatusCode;
            if (context.Response.StatusCode is 204 or 205) return Results.Empty;
            return Results.Bytes(await response.Content.ReadAsByteArrayAsync(cancellationToken), "application/octet-stream");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Json(new { error = "独立看板响应超时", retryable = true }, statusCode: 504);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            return Results.Json(new { error = "无法连接独立看板，请检查服务是否运行以及转发地址是否正确", retryable = true }, statusCode: 502);
        }
        catch (HttpRequestException)
        {
            return Results.Json(new { error = "无法读取独立看板，请检查容器网络、服务地址和响应大小" }, statusCode: 502);
        }
    }

    internal static IResult IssueProxy(HttpContext context, string pluginKey, IPluginCatalog catalog, IConfiguration configuration,
        DashboardProxyGrants grants)
    {
        if (context.Items[typeof(AdminPrincipal)] is not AdminPrincipal) return Results.Unauthorized();
        if (!PluginCatalog.SafePluginKey(pluginKey)) return Results.NotFound();
        if (catalog is not PluginCatalog host || host.GetMagpiePage(pluginKey) is not { HasDashboard: true } page)
            return Results.NotFound(new { error = "插件未启用或没有独立看板" });
        if (DashboardDestination(configuration, pluginKey, page) is not { } address)
            return Results.BadRequest(new { error = "请先配置看板转发地址" });
        if (DashboardSettings.Parse(address) is null)
            return Results.BadRequest(new { error = "独立看板的服务地址配置无效" });
        if (context.Request.Cookies["router_admin_session"] is not { Length: > 0 } sessionId)
            return Results.Unauthorized();

        var revision = DashboardSettings.Revision(address);
        var token = grants.Issue(pluginKey, revision, sessionId);
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { url = $"/api/magpie/dashboard/{token}/", title = catalog.Get(pluginKey)?.Name ?? pluginKey, revision });
    }

    internal static async Task ProxyAsync(HttpContext context, string token, string? path, IPluginCatalog catalog,
        IConfiguration configuration, IHttpClientFactory clients, DashboardProxyGrants grants, CancellationToken cancellationToken)
    {
        PrepareProxyResponse(context);
        if (!IsProxyMethod(context.Request.Method))
        {
            context.Response.Headers.Allow = "GET, HEAD, POST, PUT, PATCH, DELETE, OPTIONS";
            await WriteProxyErrorAsync(context, StatusCodes.Status405MethodNotAllowed, "不允许的请求方法");
            return;
        }

        var grant = grants.Resolve(token);
        if (grant is null || grant.ServicePort is not null)
        {
            await WriteProxyErrorAsync(context, StatusCodes.Status401Unauthorized, "看板会话已失效，请重新打开");
            return;
        }
        if (catalog is not PluginCatalog host || host.GetMagpiePage(grant.PluginKey) is not { HasDashboard: true } page)
        {
            await WriteProxyErrorAsync(context, StatusCodes.Status404NotFound, "插件未启用或看板转发已取消");
            return;
        }
        if (DashboardDestination(configuration, grant.PluginKey, page) is not { } address)
        {
            await WriteProxyErrorAsync(context, StatusCodes.Status404NotFound, "插件未启用或看板转发已取消");
            return;
        }
        if (DashboardSettings.Parse(address) is not { } root)
        {
            await WriteProxyErrorAsync(context, StatusCodes.Status500InternalServerError, "独立看板的服务地址配置无效");
            return;
        }
        if (DashboardSettings.Revision(address) != grant.Revision)
        {
            await WriteProxyErrorAsync(context, StatusCodes.Status409Conflict, "看板地址已更新，请重新打开");
            return;
        }
        if (!TryProxyTarget(root, path, context.Request.QueryString, out var target))
        {
            await WriteProxyErrorAsync(context, StatusCodes.Status400BadRequest, "非法的看板路径");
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
        if (hasBody) content = new StreamContent(context.Request.Body);
        using var request = new HttpRequestMessage(method, target) { Content = content };
        foreach (var header in context.Request.Headers)
        {
            if (header.Value.Count == 0 || ShouldSkipRequestHeader(header.Key)) continue;
            var values = header.Value.Where(value => value is not null).ToArray();
            if (values.Length == 0) continue;
            if (header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                content?.Headers.TryAddWithoutValidation(header.Key, values);
            else
                request.Headers.TryAddWithoutValidation(header.Key, values);
        }

        using var client = clients.CreateClient("MagpieDashboardProxy");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400 && response.StatusCode != System.Net.HttpStatusCode.NotModified)
            {
                await WriteProxyErrorAsync(context, StatusCodes.Status502BadGateway, "请配置看板最终地址，转发不跟随重定向");
                return;
            }

            CopyProxyResponseHeaders(response, context.Response.Headers);
            context.Response.StatusCode = (int)response.StatusCode;
            if (HttpMethods.IsHead(context.Request.Method) ||
                context.Response.StatusCode is StatusCodes.Status204NoContent or StatusCodes.Status205ResetContent or StatusCodes.Status304NotModified)
            {
                await context.Response.StartAsync(cancellationToken);
                return;
            }

            if (HttpMethods.IsGet(context.Request.Method) &&
                await RewriteProxyResponseAsync(response, $"/api/magpie/dashboard/{Uri.EscapeDataString(token)}/", cancellationToken) is { } rewritten)
            {
                context.Response.ContentLength = rewritten.Length;
                await context.Response.Body.WriteAsync(rewritten, cancellationToken);
                return;
            }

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
                await WriteProxyErrorAsync(context, StatusCodes.Status504GatewayTimeout, "独立看板响应超时", retryable: true);
            else context.Abort();
        }
        catch (HttpRequestException exception) when (exception.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            if (!context.Response.HasStarted)
                await WriteProxyErrorAsync(context, StatusCodes.Status502BadGateway,
                    "无法连接看板服务，请检查服务是否运行以及转发地址是否正确", retryable: true);
            else context.Abort();
        }
        catch (HttpRequestException)
        {
            if (!context.Response.HasStarted)
                await WriteProxyErrorAsync(context, StatusCodes.Status502BadGateway, "无法读取看板响应");
            else context.Abort();
        }
    }

    private static readonly HashSet<string> SkippedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Cookie", "Authorization", "Origin", "Referer", "Connection", "Proxy-Connection", "Keep-Alive",
        "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade",
        "Content-Length",
        "Accept-Encoding", "Forwarded", "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Real-IP",
        "If-Match", "If-None-Match", "If-Modified-Since", "If-Unmodified-Since"
    };

    internal static bool TryProxyTarget(Uri root, string? path, QueryString query, out string target)
    {
        // 每段分别编码，始终使用服务端配置的主机、端口和路径前缀。
        var segments = (path ?? "").Split('/');
        if (segments.Any(p => p is "." or ".." || p.Contains('\\') || p.Contains('%') || p.Any(char.IsControl)))
        {
            target = string.Empty;
            return false;
        }
        target = root.AbsoluteUri + string.Join('/', segments.Select(Uri.EscapeDataString)) + query.ToUriComponent();
        return true;
    }

    internal static async Task<byte[]?> RewriteProxyResponseAsync(HttpResponseMessage response, string prefix, CancellationToken token)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var isHtml = string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase);
        var isCss = string.Equals(mediaType, "text/css", StringComparison.OrdinalIgnoreCase);
        if ((!isHtml && !isCss) || response.Content.Headers.ContentLength is > MaxRewritableResponseBytes) return null;

        var bytes = await response.Content.ReadAsByteArrayAsync(token);
        if (bytes.Length > MaxRewritableResponseBytes) return null;
        var encoding = ResponseEncoding(response);
        var text = encoding.GetString(bytes);
        var rewritten = isHtml ? RewriteHtml(text, prefix) : RewriteCss(text, prefix);
        return encoding.GetBytes(rewritten);
    }

    private static string RewriteHtml(string html, string prefix)
    {
        html = RootHtmlAttribute.Replace(html, match =>
        {
            var url = match.Groups["url"].Value;
            if (url.StartsWith(prefix, StringComparison.Ordinal)) return match.Value;
            var quote = match.Groups["quote"].Value;
            return match.Groups["head"].Value + quote + prefix + url[1..] + quote;
        });
        html = RewriteCss(html, prefix);
        var shim = ProxyShimTemplate.Replace("__ROUTER2API_PROXY_PREFIX__",
            JsonSerializer.Serialize(prefix), StringComparison.Ordinal);
        var anchor = HtmlMetaCharset.Match(html);
        if (!anchor.Success) anchor = HtmlHead.Match(html);
        return anchor.Success ? html.Insert(anchor.Index + anchor.Length, shim) : shim + html;
    }

    private static string RewriteCss(string css, string prefix)
    {
        css = CssRootUrl.Replace(css, match =>
        {
            var url = match.Groups["url"].Value;
            if (url.StartsWith(prefix, StringComparison.Ordinal)) return match.Value;
            var quote = match.Groups["quote"].Value;
            return $"url({quote}{prefix}{url[1..]}{quote})";
        });
        return CssRootImport.Replace(css, match =>
        {
            var url = match.Groups["url"].Value;
            if (url.StartsWith(prefix, StringComparison.Ordinal)) return match.Value;
            var quote = match.Groups["quote"].Value;
            return $"@import {quote}{prefix}{url[1..]}{quote}";
        });
    }

    private static Encoding ResponseEncoding(HttpResponseMessage response)
    {
        var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(charset)) return Encoding.UTF8;
        try { return Encoding.GetEncoding(charset); }
        catch (ArgumentException) { return Encoding.UTF8; }
    }

    private static string? DashboardDestination(IConfiguration configuration, string pluginKey, MagpiePage? page)
        => DashboardSettings.Destination(configuration, pluginKey)
            ?? (page?.DefaultPort is { } port ? $"http://127.0.0.1:{port}/" : null);

    private static void PrepareProxyResponse(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.ContentSecurityPolicy =
            "sandbox allow-scripts allow-forms allow-popups allow-popups-to-escape-sandbox allow-downloads allow-modals; frame-ancestors 'self'";
        headers["Cross-Origin-Resource-Policy"] = "cross-origin";
        headers["X-Accel-Buffering"] = "no";
        headers.AccessControlAllowOrigin = "*";
        headers.AccessControlExposeHeaders = "Content-Disposition";
        headers.AccessControlAllowMethods = "GET, HEAD, POST, PUT, PATCH, DELETE, OPTIONS";
        var requested = context.Request.Headers["Access-Control-Request-Headers"].ToString();
        headers.AccessControlAllowHeaders = !string.IsNullOrWhiteSpace(requested) && !requested.Any(ch => ch is '\r' or '\n')
            ? requested : "Content-Type, X-WorkBuddy-Requested-With";
        if (context.Request.Headers["Access-Control-Request-Private-Network"] == "true")
            headers["Access-Control-Allow-Private-Network"] = "true";
    }

    internal static bool ShouldSkipRequestHeader(string name, bool keepOriginAndAuthorization = false)
        => (SkippedRequestHeaders.Contains(name) &&
            !(keepOriginAndAuthorization &&
              (string.Equals(name, "Origin", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase))))
            || name.StartsWith("Sec-Fetch-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase);

    internal static bool IsProxyMethod(string method)
        => HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsPost(method)
            || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method)
            || HttpMethods.IsOptions(method);

    internal static void CopyProxyResponseHeaders(HttpResponseMessage response, IHeaderDictionary target)
    {
        Copy(response.Content.Headers, target, "Content-Type");
        Copy(response.Content.Headers, target, "Content-Disposition");
        Copy(response.Content.Headers, target, "Content-Language");
        Copy(response.Content.Headers, target, "Content-Range");
        Copy(response.Headers, target, "Retry-After");

        static void Copy(HttpHeaders source, IHeaderDictionary destination, string name)
        {
            if (source.TryGetValues(name, out var values)) destination[name] = values.ToArray();
        }
    }

    internal static async Task WriteProxyErrorAsync(HttpContext context, int statusCode, string error, bool retryable = false)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }
        await Results.Json(new { error, retryable }, statusCode: statusCode).ExecuteAsync(context);
    }
}
