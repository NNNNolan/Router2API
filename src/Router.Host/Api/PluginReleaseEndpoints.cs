using Router.Host.Plugins;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace Router.Host.Api;

public static class PluginReleaseEndpoints
{
    public static void Map(WebApplication app)
    {
        var magpie = app.MapGroup("/api/admin/magpie");
        magpie.MapGet("/sources", (PluginReleaseService service, CancellationToken token)
            => Execute(() => service.SourcesAsync(token)));
        magpie.MapPost("/sources", (MagpieSourceInput input, PluginReleaseService service, CancellationToken token)
            => Execute(() => service.AddSourceAsync(input, token)));
        magpie.MapDelete("/sources/{id}", (string id, PluginReleaseService service, CancellationToken token)
            => Execute(() => service.RemoveSourceAsync(id, token)));
        magpie.MapGet("/market", (string source, PluginReleaseService service, CancellationToken token)
            => Execute(() => service.MagpieMarketAsync(source, token)));
        magpie.MapGet("/stats", (PluginReleaseService service, CancellationToken token)
            => Execute(() => service.MagpieStatsAsync(token)));
        magpie.MapGet("/model-filters", (PluginCatalog catalog, CancellationToken token)
            => Execute(() => catalog.MagpieModelFiltersAsync(token)));
        magpie.MapPost("/resolve", (MagpieSelection request, PluginReleaseService service, CancellationToken token)
            => Execute(() => service.ResolveMagpieAsync(request, token)));
        magpie.MapPost("/install", (MagpieSelection request, PluginReleaseService service, CancellationToken token)
            => Execute(() => service.InstallMagpieAsync(request, token)));
        app.MapPost("/api/admin/magpie/{id}/login", (string id, MagpieLogin request, PluginCatalog catalog, CancellationToken token)
            => Execute(() => catalog.MagpieLoginAsync(id, request, token)))
            .WithMetadata(new RequestSizeLimitAttribute(65536));
        app.MapGet("/api/admin/magpie/{id}/usage", (string id, string provider, string accountId, PluginCatalog catalog, CancellationToken token)
            => Execute(() => catalog.MagpieUsageAsync(id, provider, accountId, token)));
        magpie.MapGet("/checkins", (PluginCatalog catalog, CancellationToken token)
            => Execute(() => catalog.MagpieCheckinProvidersAsync(token)));
        app.MapPut("/api/admin/magpie/{id}/checkin", (string id, MagpieCheckinSetting request, PluginCatalog catalog, CancellationToken token)
            => Execute(() => catalog.SetMagpieCheckinAsync(id, request.Provider, request.Enabled, token)))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        app.MapPost("/api/admin/magpie/{id}/checkin", (string id, MagpieCheckinRun request, PluginCatalog catalog, CancellationToken token)
            => Execute(() => catalog.RunMagpieCheckinAsync(id, request.Provider, request.AccountId, token)))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        app.MapPut("/api/admin/magpie/{id}/option", (string id, MagpieOption request, PluginCatalog catalog, CancellationToken token)
            => Execute(() => catalog.SetMagpieOptionAsync(id, request, token)))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        app.MapGet("/api/admin/magpie/{id}/model-filter", (string id, PluginCatalog catalog, CancellationToken token)
            => Execute(() => catalog.MagpieModelFilterAsync(id, token)));
        app.MapPut("/api/admin/magpie/{id}/model-filter", (string id, MagpieModelFilterUpdate request, PluginCatalog catalog, CancellationToken token)
            => Execute(() => catalog.SetMagpieModelFilterAsync(id, request, token)))
            .WithMetadata(new RequestSizeLimitAttribute(256 * 1024));
        app.MapPost("/api/admin/plugins/upload", UploadAsync)
            .WithMetadata(new RequestSizeLimitAttribute(PluginReleaseService.MaxArchiveBytes + 1024 * 1024));
        app.MapGet("/api/admin/plugin-repositories", async (PluginReleaseService service, CancellationToken token)
            => await Execute(() => service.RepositoriesAsync(token)));
        app.MapPost("/api/admin/plugin-repositories", async (RepositoryRequest request, PluginReleaseService service, CancellationToken token)
            => await Execute(() => service.AddRepositoryAsync(request.Owner, request.Repo, token)));
        app.MapGet("/api/admin/plugin-repositories/{owner}/{repo}/releases", async
            (string owner, string repo, PluginReleaseService service, CancellationToken token)
            => await Execute(() => service.ReleasesAsync(owner, repo, token)));
        app.MapGet("/api/admin/plugin-repositories/{owner}/{repo}/releases/{tag}", async
            (string owner, string repo, string tag, PluginReleaseService service, CancellationToken token)
            => await Execute(() => service.IndexAsync(owner, repo, tag, token)));
        app.MapPost("/api/admin/plugin-repositories/install", async
            (InstallRequest request, PluginReleaseService service, CancellationToken token)
            => await Execute(async () =>
            {
                await service.InstallAsync(request.Owner, request.Repo, request.Tag, request.PluginIds ?? [], token);
                return new { installed = request.PluginIds };
            }));
        app.MapGet("/api/admin/plugin-updates", async (PluginReleaseService service, CancellationToken token)
            => await Execute(() => service.UpdatesAsync(token)));
        app.MapGet("/api/admin/plugin-installations", async (PluginReleaseService service, CancellationToken token)
            => await Execute(() => service.InstallationsAsync(token)));
        app.MapDelete("/api/admin/plugins/{pluginKey}", async
            (string pluginKey, PluginCatalog catalog, PluginReleaseService service, CancellationToken token) =>
            {
                try
                {
                    if (!await catalog.RemovePackageAsync(pluginKey, token)) return Results.NotFound();
                    await service.ForgetAsync(pluginKey, token);
                    return Results.NoContent();
                }
                catch (InvalidOperationException exception)
                { return Results.Conflict(new { error = exception.Message }); }
            });
        MagpiePublicLoginEndpoints.Map(app);
    }

    internal static async Task<IResult> UploadAsync(HttpRequest request, PluginReleaseService service, CancellationToken token)
    {
        const long maxRequestBytes = PluginReleaseService.MaxArchiveBytes + 1024 * 1024;
        if (request.ContentLength > maxRequestBytes)
            return Results.Json(new { error = "Plugin ZIP must not exceed 100 MiB." }, statusCode: 413);
        var limit = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = maxRequestBytes;
        if (!request.HasFormContentType || !request.ContentType!.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest(new { error = "Upload one ZIP using multipart/form-data field 'file'." });
        return await Execute(async () =>
        {
            var form = await request.ReadFormAsync(new FormOptions
            {
                MultipartBodyLengthLimit = PluginReleaseService.MaxArchiveBytes,
                ValueCountLimit = 4
            }, token);
            if (form.Files.Count != 1 || form.Files[0].Name != "file")
                throw new ArgumentException("Upload exactly one plugin ZIP in field 'file'.");
            var file = form.Files[0];
            if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || file.Length <= 0
                || file.Length > PluginReleaseService.MaxArchiveBytes)
                throw new ArgumentException("Select a non-empty ZIP no larger than 100 MiB.");
            await using var input = file.OpenReadStream();
            return await service.UploadAsync(input, token);
        });
    }

    internal static async Task<IResult> Execute<T>(Func<Task<T>> action)
    {
        try { return Results.Ok(await action()); }
        catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        catch (InvalidDataException exception) { return Results.BadRequest(new { error = exception.Message }); }
        catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
        catch (HttpRequestException exception)
        { return Results.Json(new { error = "插件源请求失败，检查网络连接后重试。", status = exception.StatusCode }, statusCode: 502); }
        catch (OperationCanceledException)
        { return Results.Json(new { error = "插件操作超时或已取消。" }, statusCode: 504); }
    }

    public sealed record RepositoryRequest(string Owner, string Repo);
    public sealed record InstallRequest(string Owner, string Repo, string Tag, string[]? PluginIds);
}
