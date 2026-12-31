using System.IO.Compression;
using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.ResponseCompression;
using Router.Contracts.Host;
using Router.Host.Api;
using Router.Host.Configuration;
using Router.Host.Plugins;
using Router.Host.Pipeline;
using Router.Host.Security;
using Router.Host.Services;
using Router.Host.Tracing;
using Router.Host.Web;
using Router.Infrastructure;
using Router.Infrastructure.Persistence;
using Router.Infrastructure.Services.Privacy;
using Router.Host.Privacy;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Configuration.AddEnvironmentVariables("ROUTER2API_");
builder.Configuration.AddUserSecrets<Program>(optional: true);
var configDirectory = Path.Combine(Directory.GetCurrentDirectory(), "Config");
builder.Configuration.AddJsonFile(
    Path.Combine(configDirectory, "Config.json"),
    optional: true,
    reloadOnChange: true);

var forwardedHeadersConfiguration = builder.Configuration.GetSection("ForwardedHeaders");
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
                            | ForwardedHeaders.XForwardedProto
                            | ForwardedHeaders.XForwardedHost;
    // 关键：信任所有代理（Cloudflare 出口 IP 不固定，或者你可以用 Cloudflare IP 段）
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.Services.AddOptions<AuthOptions>()
    .Bind(builder.Configuration.GetSection("Auth"));
builder.Services.AddOptions<LogRetentionOptions>()
    .Bind(builder.Configuration.GetSection("Logging"));
builder.Services.AddOptions<AppearanceOptions>()
    .Bind(builder.Configuration.GetSection("Appearance"))
    .Validate(options => AppearanceOptions.IsSupported(options.Theme), "Appearance theme must be default or minimal.")
    .Validate(options => AppearanceOptions.IsSupportedColorMode(options.ColorMode), "Appearance color mode must be light or dark.")
    .ValidateOnStart();
builder.Services.AddSingleton<PasswordHasher>();
builder.Services.AddSingleton<AdminAuthService>();
builder.Services.AddSingleton<ApiKeyService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IConfigFileService, ConfigFileService>();
builder.Services.AddOptions<PrivacyOptions>()
    .Bind(builder.Configuration.GetSection("Privacy"));
var placeholderKey = PrivacyPlaceholderKey.LoadOrCreate(configDirectory);
builder.Services.AddSingleton(services => new PrivacyRequestGuard(
    services.GetRequiredService<IOptionsMonitor<PrivacyOptions>>(), placeholderKey.Bytes));
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
    options.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(options =>
    options.Level = CompressionLevel.Fastest);
builder.Services.AddRouterInfrastructure(builder.Configuration);
builder.Services.AddSingleton<RouterPipeline>();
builder.Services.AddSingleton<PluginCatalog>();
builder.Services.AddSingleton<IPluginCatalog>(sp => sp.GetRequiredService<PluginCatalog>());
builder.Services.AddSingleton<PluginReleaseService>();
builder.Services.AddHttpClient("MagpieDashboard", client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
    client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    UseProxy = false,
    AutomaticDecompression = DecompressionMethods.All
});
builder.Services.AddHttpClient("MagpieDashboardProxy", client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    UseProxy = false,
    AutomaticDecompression = DecompressionMethods.All,
    ConnectTimeout = TimeSpan.FromSeconds(10)
});
builder.Services.AddHttpClient("MagpieMarket").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseCookies = false
});
builder.Services.AddSingleton<PluginTaskRunner>();
builder.Services.AddSingleton<IPluginTaskInvoker>(sp => sp.GetRequiredService<PluginTaskRunner>());
builder.Services.AddHostedService<PluginScheduledTaskHostedService>();
builder.Services.AddHostedService<MagpieCheckinHostedService>();
builder.Services.AddSingleton<DashboardMonitor>();
builder.Services.AddSingleton<DashboardProxyGrants>();
builder.Services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<DashboardMonitor>());
builder.Services.AddHostedService<LogCleanupHostedService>();
builder.Services.AddLogMigration();
builder.Services.AddHostedService<ModelMetadataWarmupHostedService>();
builder.Services.AddSingleton<ProxySubscriptionRefreshHostedService>();
builder.Services.AddSingleton<IProxySubscriptionRefreshQueue>(sp => sp.GetRequiredService<ProxySubscriptionRefreshHostedService>());
builder.Services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<ProxySubscriptionRefreshHostedService>());
builder.Services.AddCors(options =>
{
    options.AddPolicy("v1", policy => policy
        .AllowAnyOrigin()  // /v1走Bearer Key，不走Cookie，所以可以用*，不用AllowCredentials
        .AllowAnyMethod()  // 必须，覆盖POST/GET/OPTIONS
        .AllowAnyHeader()  // 必须，覆盖Authorization、Content-Type
    );
});
var app = builder.Build();

app.Services.GetRequiredService<IConfigFileService>().EnsureCreated();
app.Services.GetRequiredService<AdminAuthService>().MigratePlaintextPasswords();
app.Services.GetRequiredService<DatabaseInitializer>().Initialize();
var catalog = app.Services.GetRequiredService<PluginCatalog>();

app.Use((context, next) =>
{
    RawConnection.Capture(context);
    return next(context);
});
app.UseForwardedHeaders();
app.UseResponseCompression();
app.UseMiddleware<Router.Host.Web.NormalizeDuplicateContentTypeMiddleware>();
app.UseCors("v1");
app.UseMiddleware<TraceIdMiddleware>();
app.UseMiddleware<Router.Host.Security.DownstreamApiKeyMiddleware>();
app.UseMiddleware<Router.Host.Security.AdminSessionMiddleware>();

var webRoot = app.Environment.WebRootPath;
var hasFrontend = !string.IsNullOrWhiteSpace(webRoot)
    && File.Exists(Path.Combine(webRoot, "index.html"));
if (hasFrontend)
{
    app.UseDefaultFiles();
    app.UseMiddleware<PrecompressedStaticFileMiddleware>();
    app.UseStaticFiles();
}

ApiEndpoints.Map(app);
PluginReleaseEndpoints.Map(app);
MagpieMcp.Map(app);
catalog.MapEndpoints(app);

if (hasFrontend)
{
    app.MapFallback(async context =>
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(Path.Combine(webRoot!, "index.html"));
    });
}

await using (app)
{
    await app.StartAsync();
    catalog.SetMagpieAddress(ResolveMagpieAddress(app));
    await catalog.ReloadAsync(null);
    await app.WaitForShutdownAsync();
}

static string? ResolveMagpieAddress(WebApplication app)
{
    var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
    foreach (var value in addresses ?? [])
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) continue;
        var host = uri.Host is "0.0.0.0" or "::" or "[::]" or "*" or "+" or "" ? "127.0.0.1" : uri.Host;
        return $"{host}:{uri.Port}";
    }
    return null;
}

public partial class Program;
