using System.IO.Compression;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Buffers.Binary;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Plugins.UploadFixture;
using Router.Contracts.Host;
using Router.Contracts.Domain;
using Router.Contracts.Plugins;
using Router.Host.Api;
using Router.Host.Plugins;
using Router.Host.Plugins.Magpie;
using Router.Host.Security;
using Router.Host.Services;
using Router.Host.Configuration;
using Router.Infrastructure.Services;

namespace Router.Tests;

[TestClass]
public sealed class PluginUploadTests
{
    private static readonly string[] PageKeywords = ["magpie-page"];
    private static readonly string[] ToolsKeywords = ["magpie-tools"];
    private static readonly string[] UsageDayPermissions = ["usage:day"];

    [TestMethod]
    [DataRow("page-status", false)]
    [DataRow("magpie-workbuddy-tasks", true)]
    public async Task MagpieDashboardOnlyForwardsReadsForLoggedInAdminsAndEnabledPages(string name, bool knownPort)
    {
        await using var fixture = new Fixture();
        using var archive = Zip(new()
        {
            ["package.json"] = JsonSerializer.SerializeToUtf8Bytes(new
            {
                name, version = "1.0.0",
                magpie = new { page = new { file = "page/index.html" }, options = new { dashboardUrl = "" } }
            }),
            ["page/index.html"] = "<h1>Status</h1>"u8.ToArray()
        });
        var id = (await fixture.Service.UploadAsync(archive, CancellationToken.None)).PluginKey;
        var upstream = WebApplication.CreateBuilder();
        upstream.Logging.ClearProviders();
        upstream.WebHost.UseTestServer();
        await using var panel = upstream.Build();
        var reads = new List<string>();
        panel.Run(async context =>
        {
            context.Request.Headers.Cookie.ToString().Should().BeEmpty();
            context.Request.Headers.Authorization.ToString().Should().BeEmpty();
            context.Request.Host.Value.Should().Be("panel:8081");
            reads.Add(context.Request.Path + context.Request.QueryString);
            context.Response.Headers.SetCookie = "untrusted=1";
            context.Response.ContentType = "text/html";
            if (context.Request.Path == "/ui/redirect") context.Response.Redirect("https://example.invalid");
            else await context.Response.WriteAsync("<h1>OK</h1>");
        });
        await panel.StartAsync();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        var setting = "Plugins:Magpie:Dashboards:" + id;
        var monitorSetting = DashboardSettings.MonitoringSection + ":" + id;
        builder.Configuration[setting] = "http://panel:8081/ui/";
        var config = new Mock<IConfigFileService>();
        config.Setup(service => service.SaveAsync(It.IsAny<ConfigUpdateRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ConfigUpdateRequest, CancellationToken>((request, _) =>
            {
                var change = request.Dashboard!;
                if (change.Address is not null) builder.Configuration[setting] = change.Address;
                if (change.Monitoring.HasValue || change.Address == "")
                    builder.Configuration[monitorSetting] = (change.Monitoring ?? false).ToString();
            })
            .ReturnsAsync((ConfigSnapshot)null!);
        var events = new List<PluginLog>();
        var firstEvent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logs = new Mock<IPluginLogSink>();
        logs.Setup(sink => sink.WriteAsync(It.IsAny<PluginLog>(), It.IsAny<CancellationToken>()))
            .Callback<PluginLog, CancellationToken>((item, _) =>
            {
                events.Add(item);
                firstEvent.TrySetResult();
            }).Returns(Task.CompletedTask);
        builder.Services.AddSingleton(logs.Object);
        builder.Services.AddSingleton<DashboardMonitor>();
        builder.Services.AddSingleton<DashboardProxyGrants>();
        builder.Services.AddSingleton(config.Object);
        builder.Services.AddSingleton<IPluginCatalog>(fixture.Catalog);
        builder.Services.AddHttpClient("MagpieDashboard").ConfigurePrimaryHttpMessageHandler(() => panel.GetTestServer().CreateHandler());
        var password = Guid.NewGuid().ToString("N");
        builder.Services.Configure<AuthOptions>(options => options.Admin.Users = [
            new() { Username = "owner", Password = password },
            new() { Username = "reader", Password = password, Roles = ["viewer"] }
        ]);
        builder.Services.AddSingleton<PasswordHasher>();
        builder.Services.AddSingleton<AdminAuthService>();
        await using var app = builder.Build();
        app.UseMiddleware<AdminSessionMiddleware>();
        ApiEndpoints.MapPluginPages(app);
        await app.StartAsync();
        using var client = app.GetTestClient();
        var auth = app.Services.GetRequiredService<AdminAuthService>();
        var prefix = $"/api/admin/plugins/{id}/";
        var route = prefix + "dashboard/";
        const string settings = "/api/admin/magpie/dashboards";
        var check = settings + "/" + id + "/status";
        (await client.GetAsync(check)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync(settings)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var viewer = auth.Login("reader", password).SessionId!;
        client.DefaultRequestHeaders.Add("Cookie", "router_admin_session=" + viewer);
        (await client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(check)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        client.DefaultRequestHeaders.Clear();
        var admin = auth.Login("owner", password).SessionId!;
        client.DefaultRequestHeaders.Add("Cookie", "router_admin_session=" + admin);
        client.DefaultRequestHeaders.Add("Authorization", "Bearer " + Guid.NewGuid());
        (await client.GetStringAsync(prefix + "page")).Should().Contain("magpie-dashboard").And.NotContain("panel:8081");
        using var index = await client.GetAsync(route);
        (await index.Content.ReadAsStringAsync()).Should().Be("<h1>OK</h1>");
        index.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
        index.Headers.CacheControl!.NoStore.Should().BeTrue();
        index.Headers.Contains("Set-Cookie").Should().BeFalse();
        (await client.GetAsync(route + "assets/main.js?v=3")).EnsureSuccessStatusCode();
        (await client.GetAsync(route + "redirect")).StatusCode.Should().Be(HttpStatusCode.BadGateway);
        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, route));
        head.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await client.PostAsync(route + "action", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(route + "a%2Fb")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var revision = DashboardSettings.Revision(builder.Configuration[setting]);
        (await client.GetAsync(check)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.GetStringAsync(check + "?revision=" + revision)).Should().Contain("online").And.NotContain("<h1>");
        (await client.GetStringAsync(settings)).Should().Contain(id).And.Contain(revision);
        Task<HttpResponseMessage> Save(string address) => client.PutAsJsonAsync(settings + "/" + id, new { address, revision });
        Task<HttpResponseMessage> Monitor(bool monitoring) => client.PutAsJsonAsync(settings + "/" + id, new { monitoring, revision });
        (await Monitor(true)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Save("http://panel:8081/v2/")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var csrf = Guid.NewGuid().ToString("N");
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", $"router_admin_session={admin}; router_admin_csrf={csrf}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        (await Save("https://user@panel/")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var monitor = app.Services.GetRequiredService<DashboardMonitor>();
        await monitor.RefreshAsync(CancellationToken.None);
        monitor.Latest(id).Should().BeNull();
        (await Monitor(true)).EnsureSuccessStatusCode();
        await monitor.StartAsync(CancellationToken.None);
        await firstEvent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await monitor.StopAsync(CancellationToken.None);
        await monitor.RefreshAsync(CancellationToken.None);
        monitor.Latest(id)!.Health.State.Should().Be("online");
        events.Should().ContainSingle().Which.EventType.Should().Be("dashboard.monitor");
        (await client.GetStringAsync(settings)).Should().Contain("online");
        (await Save("http://panel:8081/v2/")).EnsureSuccessStatusCode();
        monitor.Latest(id).Should().BeNull();
        await monitor.RefreshAsync(CancellationToken.None);
        monitor.Latest(id)!.Health.State.Should().Be("online");
        client.DefaultRequestHeaders.Add("X-Panel-Revision", revision);
        (await client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        client.DefaultRequestHeaders.Remove("X-Panel-Revision");
        (await client.GetAsync(route)).EnsureSuccessStatusCode();
        revision = DashboardSettings.Revision(builder.Configuration[setting]);
        (await Monitor(false)).EnsureSuccessStatusCode();
        (await client.GetAsync(route)).EnsureSuccessStatusCode();
        await monitor.RefreshAsync(CancellationToken.None);
        monitor.Latest(id).Should().BeNull();
        events.Last().Message.Should().Contain("停止");
        (await Save("")).EnsureSuccessStatusCode();
        if (knownPort)
        {
            var result = await client.GetFromJsonAsync<JsonElement>(check);
            result.GetProperty("port").GetInt32().Should().Be(4390);
            result.GetProperty("state").GetString().Should().BeOneOf("unbound", "listening");
        }
        else
        {
            (await client.GetAsync(check)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            revision = "";
            (await Monitor(true)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        (await client.GetAsync(prefix + "page?direct=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        auth.Logout(admin);
        (await client.GetAsync(route + "assets/main.js")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("Cookie", "router_admin_session=" + auth.Login("owner", password).SessionId);
        builder.Configuration[setting] = null;
        (await client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        builder.Configuration[setting] = "http://panel:8081/";
        await fixture.Catalog.SetEnabledAsync(id, false);
        (await client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        app.Services.GetRequiredService<IOptionsMonitor<AuthOptions>>().CurrentValue.Admin.Enabled = false;
        (await client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync(settings)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        reads.Should().Equal("/ui/", "/ui/assets/main.js?v=3", "/ui/redirect", "/ui/", "/ui/", "/v2/", "/v2/", "/v2/");
    }

    [TestMethod]
    public async Task MagpieDashboardProxyForwardsFullRequestsWithSessionBoundToken()
    {
        await using var fixture = new Fixture();
        using var archive = Zip(new()
        {
            ["package.json"] = JsonSerializer.SerializeToUtf8Bytes(new
            {
                name = "magpie-workbuddy-tasks", version = "1.0.0",
                magpie = new { page = new { file = "page/index.html" }, options = new { dashboardUrl = "" } }
            }),
            ["page/index.html"] = "<h1>Status</h1>"u8.ToArray()
        });
        var id = (await fixture.Service.UploadAsync(archive, CancellationToken.None)).PluginKey;

        var calls = new List<(string Method, string Target, string Body, string ContentType,
            string RequestedWith, string Cookie, string Authorization, string Origin, string Referer, string Host)>();
        var upstream = WebApplication.CreateBuilder();
        upstream.Logging.ClearProviders();
        upstream.WebHost.UseTestServer();
        await using var panel = upstream.Build();
        panel.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            calls.Add((context.Request.Method, context.Request.Path + context.Request.QueryString, body,
                context.Request.ContentType ?? "", context.Request.Headers["X-WorkBuddy-Requested-With"].ToString(),
                context.Request.Headers.Cookie.ToString(), context.Request.Headers.Authorization.ToString(),
                context.Request.Headers.Origin.ToString(), context.Request.Headers.Referer.ToString(),
                context.Request.Host.Value ?? ""));
            context.Response.Headers.SetCookie = "upstream=1";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers.CacheControl = "public, max-age=3600";
            if (context.Request.Path == "/ui/redirect")
            {
                context.Response.Redirect("https://example.invalid");
                return;
            }
            if (context.Request.Path == "/ui/api/events")
            {
                context.Response.ContentType = "text/event-stream";
                await context.Response.WriteAsync("data: hello\n\n");
                await context.Response.Body.FlushAsync();
                await context.Response.WriteAsync("data: bye\n\n");
                return;
            }
            if (context.Request.Path == "/ui/page")
            {
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.WriteAsync("""
                    <!doctype html><html><head><meta charset="utf-8">
                    <link rel="stylesheet" href="/app.css">
                    <script src="/app.js"></script>
                    <link rel="stylesheet" href="https://example.invalid/external.css">
                    <link rel="stylesheet" href="//cdn.example.invalid/cdn.css">
                    </head><body><style>.hero{background:url(/hero.png)}</style></body></html>
                    """);
                return;
            }
            if (context.Request.Path == "/ui/app.css")
            {
                context.Response.ContentType = "text/css; charset=utf-8";
                await context.Response.WriteAsync("""
                    @import "/more.css";
                    body { background: url('/bg.png'); }
                    .remote { background: url(https://example.invalid/remote.png); }
                    .root { background: url(/root.png); }
                    """);
                return;
            }
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                method = context.Request.Method,
                path = context.Request.Path.Value,
                query = context.Request.QueryString.Value,
                body
            }));
        });
        await panel.StartAsync();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        var setting = "Plugins:Magpie:Dashboards:" + id;
        builder.Configuration[setting] = "http://panel:8081/ui/";
        builder.Services.AddCors(options => options.AddPolicy("v1",
            policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));
        builder.Services.AddSingleton<IPluginCatalog>(fixture.Catalog);
        builder.Services.AddSingleton(Mock.Of<IConfigFileService>());
        builder.Services.AddSingleton<DashboardProxyGrants>();
        builder.Services.AddHttpClient("MagpieDashboardProxy")
            .ConfigurePrimaryHttpMessageHandler(() => panel.GetTestServer().CreateHandler());
        var password = Guid.NewGuid().ToString("N");
        builder.Services.Configure<AuthOptions>(options => options.Admin.Users = [
            new() { Username = "owner", Password = password },
            new() { Username = "reader", Password = password, Roles = ["viewer"] }
        ]);
        builder.Services.AddSingleton<PasswordHasher>();
        builder.Services.AddSingleton<AdminAuthService>();
        await using var app = builder.Build();
        app.UseCors("v1");
        app.UseMiddleware<AdminSessionMiddleware>();
        ApiEndpoints.MapPluginPages(app);
        await app.StartAsync();

        using var client = app.GetTestClient();
        var auth = app.Services.GetRequiredService<AdminAuthService>();
        var issue = $"/api/admin/magpie/dashboards/{id}/proxy";
        (await client.PostAsync(issue, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var viewer = auth.Login("reader", password).SessionId!;
        client.DefaultRequestHeaders.Add("Cookie", "router_admin_session=" + viewer);
        (await client.PostAsync(issue, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        client.DefaultRequestHeaders.Clear();
        var admin = auth.Login("owner", password).SessionId!;
        client.DefaultRequestHeaders.Add("Cookie", "router_admin_session=" + admin);
        (await client.PostAsync(issue, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var csrf = Guid.NewGuid().ToString("N");
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("Cookie", $"router_admin_session={admin}; router_admin_csrf={csrf}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        using var issued = await client.PostAsync(issue, null);
        issued.EnsureSuccessStatusCode();
        var payload = await issued.Content.ReadFromJsonAsync<JsonElement>();
        var url = payload.GetProperty("url").GetString()!;
        url.Should().StartWith("/api/magpie/dashboard/").And.EndWith("/");
        payload.GetProperty("revision").GetString().Should().Be(DashboardSettings.Revision(builder.Configuration[setting]));

        using var frame = app.GetTestClient();
        using (var state = new HttpRequestMessage(HttpMethod.Get, url + "api/state?refresh=1"))
        {
            state.Headers.Add("Cookie", "router_admin_session=" + admin);
            state.Headers.Add("Authorization", "Bearer leaked");
            state.Headers.Add("Origin", "http://evil.example");
            state.Headers.Add("Referer", "http://evil.example/page");
            using var response = await frame.SendAsync(state);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.GetValues("Access-Control-Allow-Origin").Should().Equal("*");
            response.Headers.Contains("Set-Cookie").Should().BeFalse();
            response.Headers.Contains("X-Frame-Options").Should().BeFalse();
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            response.Headers.GetValues("Content-Security-Policy").Should().ContainSingle()
                .Which.Should().Contain("sandbox").And.Contain("frame-ancestors 'self'");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            json.RootElement.GetProperty("query").GetString().Should().Be("?refresh=1");
        }
        var read = calls[^1];
        read.Method.Should().Be("GET");
        read.Target.Should().Be("/ui/api/state?refresh=1");
        read.Cookie.Should().BeEmpty();
        read.Authorization.Should().BeEmpty();
        read.Origin.Should().BeEmpty();
        read.Referer.Should().BeEmpty();
        read.Host.Should().Be("panel:8081");

        using (var run = new HttpRequestMessage(HttpMethod.Post, url + "api/run?x=1")
        {
            Content = new StringContent("""{"legs":["daily"]}""", Encoding.UTF8, "application/json")
        })
        {
            run.Headers.Add("X-WorkBuddy-Requested-With", "1");
            using var response = await frame.SendAsync(run);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var echoed = await response.Content.ReadFromJsonAsync<JsonElement>();
            echoed.GetProperty("method").GetString().Should().Be("POST");
            echoed.GetProperty("query").GetString().Should().Be("?x=1");
            echoed.GetProperty("body").GetString().Should().Be("""{"legs":["daily"]}""");
        }
        var write = calls[^1];
        write.Method.Should().Be("POST");
        write.Target.Should().Be("/ui/api/run?x=1");
        write.ContentType.Should().StartWith("application/json");
        write.RequestedWith.Should().Be("1");
        write.Cookie.Should().BeEmpty();
        write.Origin.Should().BeEmpty();

        using (var preflight = new HttpRequestMessage(HttpMethod.Options, url + "api/run"))
        {
            preflight.Headers.Add("Origin", "null");
            preflight.Headers.Add("Access-Control-Request-Method", "POST");
            preflight.Headers.Add("Access-Control-Request-Headers", "x-workbuddy-requested-with,content-type");
            using var response = await frame.SendAsync(preflight);
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);
            response.Headers.GetValues("Access-Control-Allow-Origin").Should().Equal("*");
            response.Headers.GetValues("Access-Control-Allow-Methods").Should().Contain(value => value.Contains("POST"));
            response.Headers.GetValues("Access-Control-Allow-Headers")
                .Should().Contain(value => value.Contains("x-workbuddy-requested-with", StringComparison.OrdinalIgnoreCase));
        }
        calls.Should().HaveCount(2);

        using (var pageResponse = await frame.GetAsync(url + "page"))
        {
            pageResponse.EnsureSuccessStatusCode();
            pageResponse.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
            var html = await pageResponse.Content.ReadAsStringAsync();
            html.Should().Contain($"href=\"{url}app.css\"").And.Contain($"src=\"{url}app.js\"")
                .And.Contain($"url({url}hero.png)")
                .And.Contain($"const prefix = \"{url}\"")
                .And.Contain("href=\"https://example.invalid/external.css\"")
                .And.Contain("href=\"//cdn.example.invalid/cdn.css\"");
            html.IndexOf("const prefix = ", StringComparison.Ordinal)
                .Should().BeGreaterThan(html.IndexOf("<meta charset=", StringComparison.Ordinal));
        }
        using (var cssResponse = await frame.GetAsync(url + "app.css"))
        {
            cssResponse.EnsureSuccessStatusCode();
            var css = await cssResponse.Content.ReadAsStringAsync();
            css.Should().Contain($"@import \"{url}more.css\"")
                .And.Contain($"url('{url}bg.png')")
                .And.Contain($"url({url}root.png)")
                .And.Contain("url(https://example.invalid/remote.png)");
        }

        using (var events = await frame.GetAsync(url + "api/events"))
        {
            events.StatusCode.Should().Be(HttpStatusCode.OK);
            events.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
            events.Headers.GetValues("X-Accel-Buffering").Should().Equal("no");
            (await events.Content.ReadAsStringAsync()).Should().Be("data: hello\n\ndata: bye\n\n");
        }
        (await frame.GetAsync(url + "redirect")).StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await frame.GetAsync(url + "a%2Fb")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await frame.GetAsync("/api/magpie/dashboard/not-a-token/api/state")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        builder.Configuration[setting] = "http://panel:8081/v2/";
        (await frame.GetAsync(url + "api/state")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        builder.Configuration[setting] = "http://panel:8081/ui/";

        auth.Logout(admin);
        (await frame.GetAsync(url + "api/state")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        auth.Logout(viewer);
        var nextAdmin = auth.Login("owner", password).SessionId!;
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", $"router_admin_session={nextAdmin}; router_admin_csrf={csrf}");
        using var renewed = await client.PostAsync(issue, null);
        renewed.EnsureSuccessStatusCode();
        var nextUrl = (await renewed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
        await fixture.Catalog.SetEnabledAsync(id, false);
        (await frame.GetAsync(nextUrl + "api/state")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        builder.Configuration[setting] = null;
        await fixture.Catalog.SetEnabledAsync(id, true);
        var thirdAdmin = auth.Login("owner", password).SessionId!;
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", $"router_admin_session={thirdAdmin}; router_admin_csrf={csrf}");
        using var third = await client.PostAsync(issue, null);
        third.EnsureSuccessStatusCode();
        var defaultPayload = await third.Content.ReadFromJsonAsync<JsonElement>();
        var defaultRevision = DashboardSettings.Revision("http://127.0.0.1:4390/");
        defaultPayload.GetProperty("revision").GetString().Should().Be(defaultRevision);
        var defaultUrl = defaultPayload.GetProperty("url").GetString()!;
        using var defaultFrame = app.GetTestClient();
        using (var response = await defaultFrame.GetAsync(defaultUrl + "api/state?refresh=1"))
        {
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            json.RootElement.GetProperty("path").GetString().Should().Be("/api/state");
            json.RootElement.GetProperty("query").GetString().Should().Be("?refresh=1");
        }
        calls[^1].Host.Should().Be("127.0.0.1:4390");
    }

    [TestMethod]
    public async Task MagpieProjectionDropsLegacyDuplicateAccountKeys()
    {
        const string accountId = "8994e4d8d3d3439ba36a1d3d1004a9fb";
        const string uid = "65677a3c-978c-4b64-8341-a54a8909d6fe";
        var auth = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["type"] = "oauth", ["accountId"] = "Nolan", ["uid"] = uid, ["access"] = "access-token"
        });
        var account = new Account
        {
            Id = accountId,
            PluginKey = "magpie-workbuddy",
            Platform = "workbuddy",
            Label = "Nolan",
            Credential = new MagpieCredential(accountId, auth)
        };
        var accounts = new Mock<IAccountService>();
        accounts.Setup(service => service.QueryAsync(It.IsAny<AccountQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AccountQuery query, CancellationToken _) =>
                new PagedResult<Account>([account], query.Page, query.PageSize, 1));

        await using var fixture = new Fixture(accounts.Object);
        using var archive = Zip(new()
        {
            ["package.json"] = JsonSerializer.SerializeToUtf8Bytes(new
            {
                name = "magpie-workbuddy-tasks", version = "1.0.0",
                magpie = new { page = new { file = "page/index.html" }, options = new { dashboardUrl = "" } }
            }),
            ["page/index.html"] = "<h1>Tasks</h1>"u8.ToArray()
        });
        await fixture.Service.UploadAsync(archive, CancellationToken.None);
        await fixture.Catalog.ReloadAsync(null, CancellationToken.None);

        var root = Path.Combine(fixture.Root, ".magpie");
        Directory.CreateDirectory(root);
        var authPath = Path.Combine(root, "plugin-auth.json");
        var projectedKey = "workbuddy#" + accountId;
        var legacy = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [projectedKey] = auth,
            ["workbuddy"] = auth,
            ["workbuddy#external"] = JsonSerializer.SerializeToElement(new Dictionary<string, object>
            {
                ["type"] = "oauth", ["accountId"] = "Other", ["uid"] = "external-uid", ["access"] = "other"
            })
        });
        await File.WriteAllTextAsync(authPath, legacy);

        await fixture.Catalog.ReloadAsync(null, CancellationToken.None);

        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(authPath));
        saved.RootElement.EnumerateObject().Select(item => item.Name)
            .Should().BeEquivalentTo(projectedKey, "workbuddy#external");
        using var keys = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "plugin-auth-keys.json")));
        keys.RootElement.EnumerateArray().Select(item => item.GetString()!).Should().Equal(projectedKey);
    }

    [TestMethod]
    public async Task MagpiePagePublishesLocalAssetsOnlyWhileEnabled()
    {
        await using var fixture = new Fixture();
        const string id = "magpie-page-usage";
        var manifest = new
        {
            name = "@magpie-community/page-usage", version = "1.0.0",
            magpie = new
            {
                page = new { file = "page/index.html", titles = new { zh = "用量速览" } },
                permissions = new[] { "usage:summary" }, options = new { period = "today" }
            }
        };
        using var archive = Zip(new()
        {
            ["package.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest),
            ["page/index.html"] = "<script src='app.js'></script>"u8.ToArray(),
            ["page/app.js"] = "magpie.ready"u8.ToArray(),
            ["other.js"] = [0]
        });
        var plugin = await fixture.Service.UploadAsync(archive, CancellationToken.None);
        plugin.Runtime.Should().Be("magpie-page");
        plugin.HasMainPage.Should().BeTrue();
        plugin.MainPageTitle.Should().Be("用量速览");
        fixture.Catalog.GetMainPage(id).Should().BeNull();
        var page = fixture.Catalog.GetMagpiePage(id)!;
        page.Files.Should().ContainSingle().Which.Key.Should().Be("app.js");
        page.Permissions.Should().Equal("usage:summary");
        page.Options["period"]!.ToString().Should().Be("today");
        await fixture.Catalog.SetEnabledAsync(id, false);
        fixture.Catalog.GetMagpiePage(id).Should().BeNull();
        await fixture.Catalog.SetEnabledAsync(id, true);
        fixture.Catalog.GetMagpiePage(id)!.Html.Should().Contain("app.js");
    }

    [TestMethod]
    public async Task MagpiePageAllowsOfficialHostReadPermissions()
    {
        await using var fixture = new Fixture();
        string[] permissions = ["usage:summary", "usage:day", "providers:list"];
        using var archive = Zip(new()
        {
            ["package.json"] = JsonSerializer.SerializeToUtf8Bytes(new
            {
                name = "@magpie-community/page-day-card", version = "1.0.0",
                magpie = new { page = new { file = "page/index.html" }, permissions }
            }),
            ["page/index.html"] = "<script src='app.js'></script>"u8.ToArray(),
            ["page/app.js"] = "magpie.ready"u8.ToArray()
        });
        var plugin = await fixture.Service.UploadAsync(archive, CancellationToken.None);
        plugin.Runtime.Should().Be("magpie-page");
        fixture.Catalog.GetMagpiePage(plugin.PluginKey)!.Permissions.Should().Equal(permissions);
    }

    [TestMethod]
    public async Task MagpiePageServiceStartsBackendAndProxiesThroughHost()
    {
        if (MagpieBun.Status(null).ResolvedPath is null) Assert.Inconclusive("Install Bun to run the integration test.");
        await using var fixture = new Fixture();
        var port = FreeTcpPort();
        using var archive = Zip(new()
        {
            ["package.json"] = JsonSerializer.SerializeToUtf8Bytes(new
            {
                name = "@magpie-community/page-chat-demo", version = "1.0.0", main = "./index.mjs",
                keywords = PageKeywords,
                magpie = new
                {
                    page = new { file = "page/index.html", service = new { port, option = "port" } },
                    options = new { port }
                }
            }),
            ["page/index.html"] = "<p>connecting</p><script src='boot.js'></script>"u8.ToArray(),
            ["page/boot.js"] = "window.magpie.ready.then(() => location.replace(window.magpie.service))"u8.ToArray(),
            ["index.mjs"] = Encoding.UTF8.GetBytes($$"""
                export default {
                  id: "page-chat-demo",
                  server: async (_input, options) => {
                    const port = Number(options?.port);
                    Bun.serve({
                      hostname: "127.0.0.1",
                      port,
                      async fetch(request) {
                        const url = new URL(request.url);
                        if (url.pathname === "/api/echo") {
                          return new Response(JSON.stringify({
                            method: request.method,
                            query: url.search,
                            host: request.headers.get("host") ?? "",
                            cookie: request.headers.get("cookie") ?? "",
                            origin: request.headers.get("origin") ?? "",
                            authorization: request.headers.get("authorization") ?? "",
                            token: request.headers.get("x-demo-token") ?? "",
                            body: await request.text()
                          }), { headers: { "content-type": "application/json" } });
                        }
                        if (url.pathname === "/redirect") {
                          return Response.redirect(`http://127.0.0.1:${port}/api/echo?redirected=1`, 302);
                        }
                        if (url.pathname === "/api/stream") {
                          return new Response(new ReadableStream({
                            start(controller) {
                              const encoder = new TextEncoder();
                              controller.enqueue(encoder.encode("data: one\n\n"));
                              setTimeout(() => {
                                controller.enqueue(encoder.encode("data: two\n\n"));
                                controller.close();
                              }, 20);
                            }
                          }), { headers: { "content-type": "text/event-stream" } });
                        }
                        if (url.pathname === "/style.css") {
                          return new Response(".hero { background: url(/bg.png) }",
                            { headers: { "content-type": "text/css" } });
                        }
                        return new Response(
                          "<!doctype html><html><head><link rel='stylesheet' href='/style.css'></head><body>Hello</body></html>",
                          { headers: { "content-type": "text/html; charset=utf-8", "set-cookie": "upstream=1" } });
                      }
                    });
                    return {};
                  }
                };
                """)
        });
        var installed = await fixture.Service.UploadAsync(archive, CancellationToken.None);
        installed.Runtime.Should().Be("magpie");
        installed.State.Should().Be("Active");
        var page = fixture.Catalog.GetMagpiePage(installed.PluginKey)!;
        page.ServicePort.Should().Be(port);
        page.PageOnly.Should().BeFalse();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpClient("MagpieDashboardProxy", client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false
            });
        builder.Services.AddSingleton<IPluginCatalog>(fixture.Catalog);
        builder.Services.AddSingleton(Mock.Of<IConfigFileService>());
        builder.Services.AddSingleton<DashboardProxyGrants>();
        var password = Guid.NewGuid().ToString("N");
        builder.Services.Configure<AuthOptions>(options => options.Admin.Users = [
            new() { Username = "owner", Password = password }
        ]);
        builder.Services.AddSingleton<PasswordHasher>();
        builder.Services.AddSingleton<AdminAuthService>();
        await using var app = builder.Build();
        app.UseMiddleware<AdminSessionMiddleware>();
        ApiEndpoints.MapPluginPages(app);
        await app.StartAsync();

        using var client = app.GetTestClient();
        var pageRoute = $"/api/admin/plugins/{installed.PluginKey}/page";
        (await client.GetAsync(pageRoute)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var auth = app.Services.GetRequiredService<AdminAuthService>();
        client.DefaultRequestHeaders.Add("Cookie", "router_admin_session=" + auth.Login("owner", password).SessionId);
        var pageJson = await client.GetFromJsonAsync<JsonElement>(pageRoute);
        pageJson.GetProperty("servicePort").GetInt32().Should().Be(port);
        var serviceUrl = pageJson.GetProperty("serviceUrl").GetString()!;
        serviceUrl.Should().StartWith("/api/magpie/page-service/");

        using var frame = app.GetTestClient();
        using (var request = new HttpRequestMessage(HttpMethod.Get, serviceUrl))
        {
            request.Headers.Add("Origin", "null");
            using var response = await frame.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var html = await response.Content.ReadAsStringAsync();
            html.Should().Contain(serviceUrl + "style.css").And.Contain("const prefix = " + JsonSerializer.Serialize(serviceUrl));
            response.Headers.GetValues("Content-Security-Policy").Should().ContainSingle()
                .Which.Should().Contain("sandbox allow-scripts").And.Contain("frame-ancestors 'self'");
            response.Headers.Contains("Set-Cookie").Should().BeFalse();
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
        }
        using (var css = await frame.GetAsync(serviceUrl + "style.css"))
        {
            (await css.Content.ReadAsStringAsync()).Should().Contain("url(" + serviceUrl + "bg.png)");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Post, serviceUrl + "api/echo?x=1"))
        {
            request.Headers.Add("Origin", "null");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer page-secret");
            request.Headers.Add("X-Demo-Token", "secret-token");
            request.Content = new StringContent("{\"a\":1}", Encoding.UTF8, "application/json");
            using var response = await frame.SendAsync(request);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            json.RootElement.GetProperty("method").GetString().Should().Be("POST");
            json.RootElement.GetProperty("query").GetString().Should().Be("?x=1");
            json.RootElement.GetProperty("host").GetString().Should().Be($"127.0.0.1:{port}");
            json.RootElement.GetProperty("cookie").GetString().Should().BeEmpty();
            json.RootElement.GetProperty("origin").GetString().Should().Be("null");
            json.RootElement.GetProperty("authorization").GetString().Should().Be("Bearer page-secret");
            json.RootElement.GetProperty("token").GetString().Should().Be("secret-token");
            json.RootElement.GetProperty("body").GetString().Should().Be("{\"a\":1}");
        }
        using (var preflight = new HttpRequestMessage(HttpMethod.Options, serviceUrl + "api/echo"))
        {
            preflight.Headers.Add("Origin", "null");
            preflight.Headers.Add("Access-Control-Request-Method", "POST");
            preflight.Headers.Add("Access-Control-Request-Headers", "content-type, x-magpie-chat-token");
            using var response = await frame.SendAsync(preflight);
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);
            response.Headers.GetValues("Access-Control-Allow-Origin").Should().Contain("*");
            response.Headers.GetValues("Access-Control-Allow-Headers").Should()
                .Contain("content-type, x-magpie-chat-token");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, serviceUrl))
        {
            request.Headers.Add("Origin", "https://evil.example");
            (await frame.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        using (var response = await frame.GetAsync(serviceUrl + "redirect"))
        {
            response.StatusCode.Should().Be(HttpStatusCode.Found);
            response.Headers.Location!.ToString().Should().Be(serviceUrl + "api/echo?redirected=1");
        }
        using (var response = await frame.GetAsync(serviceUrl + "api/stream"))
        {
            response.EnsureSuccessStatusCode();
            (await response.Content.ReadAsStringAsync()).Should().Be("data: one\n\ndata: two\n\n");
        }
        (await frame.GetAsync("/api/magpie/page-service/" + new string('0', 48) + "/")).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);
        await fixture.Catalog.SetEnabledAsync(installed.PluginKey, false);
        (await frame.GetAsync(serviceUrl)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static int FreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [TestMethod]
    [DataRow("page/../index.html", null, "*页面入口*", false)]
    [DataRow("page/index.html", null, "*额外的宿主读取权限*", true)]
    public async Task MagpieRejectsUnsupportedPageBeforeInstallation(string file, string? service, string message, bool dashboard)
    {
        await using var fixture = new Fixture();
        string[] permissions = dashboard ? ["unknown"] : [];
        using var archive = Zip(new()
        {
            ["package.json"] = JsonSerializer.SerializeToUtf8Bytes(new
            {
                name = dashboard ? "demo" : "@magpie-community/page-demo", version = "1.0.0",
                main = dashboard ? "./index.mjs" : null,
                magpie = new
                {
                    page = new { file, service }, options = dashboard ? new { dashboardUrl = "" } : null,
                    permissions
                }
            })
        });
        Func<Task> install = () => fixture.Service.UploadAsync(archive, CancellationToken.None);
        await install.Should().ThrowAsync<InvalidDataException>().WithMessage(message);
        fixture.Catalog.All.Should().BeEmpty();
    }

    [TestMethod]
    public async Task MagpiePageServiceReadsDeclaredPortAndOptionOverride()
    {
        var root = Path.Combine(Path.GetTempPath(), "magpie-page-service-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "page"));
        try
        {
            var package = JsonNode.Parse("""
                {
                  "name": "@magpie-community/page-chat-demo",
                  "version": "1.0.0",
                  "main": "./index.mjs",
                  "magpie": {
                    "page": { "file": "page/index.html", "service": { "port": 3477, "option": "port" } }
                  }
                }
                """)!.AsObject();
            await File.WriteAllTextAsync(Path.Combine(root, "package.json"), package.ToJsonString());
            await File.WriteAllTextAsync(Path.Combine(root, "index.mjs"),
                "export default { server: async () => ({}) }");
            await File.WriteAllTextAsync(Path.Combine(root, "page/index.html"), "<h1>ok</h1>");

            var page = await MagpieManifest.ReadPageAsync(root, package, "Demo", CancellationToken.None);
            page.ServicePort.Should().Be(3477);
            page.PageOnly.Should().BeFalse();

            var overridden = await MagpieManifest.ReadPageAsync(root, package, "Demo", CancellationToken.None,
                new JsonObject { ["port"] = 3488 });
            overridden.ServicePort.Should().Be(3488);

            var invalid = await MagpieManifest.ReadPageAsync(root, package, "Demo", CancellationToken.None,
                new JsonObject { ["port"] = "70000" });
            invalid.ServicePort.Should().Be(3477);

            package.Remove("main");
            var indexOnly = await MagpieManifest.ReadPageAsync(root, package, "Demo", CancellationToken.None);
            indexOnly.ServicePort.Should().Be(3477);
            indexOnly.PageOnly.Should().BeFalse();

            File.Delete(Path.Combine(root, "index.mjs"));
            var pageOnly = await MagpieManifest.ReadPageAsync(root, package, "Demo", CancellationToken.None);
            pageOnly.ServicePort.Should().BeNull();
            pageOnly.PageOnly.Should().BeTrue();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task MagpiePageServicePortsMoveWhenDeclaredPortsAreBusyOrShared()
    {
        await using var fixture = new Fixture();
        using var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        var busyPort = ((IPEndPoint)busy.LocalEndpoint).Port;
        var freePort = FreeTcpPort();
        var first = new MagpiePackage("magpie-page-page-fingerprint", "@magpie-community/page-fingerprint", "first",
            new JsonObject { ["port"] = busyPort }, null);
        var second = new MagpiePackage("magpie-page-fingerprint-lab", "magpie-fingerprint-lab", "second",
            new JsonObject { ["port"] = busyPort }, null);
        var third = new MagpiePackage("magpie-page-free", "magpie-free", "third",
            new JsonObject { ["port"] = freePort }, null);
        var fixedPort = new MagpiePackage("magpie-page-fixed", "magpie-fixed", "fourth", new JsonObject(), null);

        fixture.Catalog.AssignPageServicePorts([
            (first, new MagpiePageServiceSpec(busyPort, "port")),
            (second, new MagpiePageServiceSpec(busyPort, "port")),
            (third, new MagpiePageServiceSpec(freePort, "port")),
            (fixedPort, new MagpiePageServiceSpec(busyPort, null))
        ]);

        var firstPort = first.Options["port"]!.GetValue<int>();
        var secondPort = second.Options["port"]!.GetValue<int>();
        firstPort.Should().NotBe(busyPort).And.NotBe(freePort);
        secondPort.Should().NotBe(busyPort).And.NotBe(freePort).And.NotBe(firstPort);
        third.Options["port"]!.GetValue<int>().Should().Be(freePort);
        fixedPort.Options.ContainsKey("port").Should().BeFalse();
        using var probe = new TcpListener(IPAddress.Loopback, firstPort);
        probe.Start();
    }

    [TestMethod]
    public async Task MagpieProjectionWritesAndRemovesDedicatedGatewayAddress()
    {
        await using var fixture = new Fixture();
        using var archive = Zip(new()
        {
            ["package.json"] = JsonSerializer.SerializeToUtf8Bytes(new
            {
                name = "@magpie-community/page-gateway-check",
                version = "1.0.0",
                magpie = new { page = new { file = "page/index.html" } }
            }),
            ["page/index.html"] = "<h1>ok</h1>"u8.ToArray()
        });
        var installed = await fixture.Service.UploadAsync(archive, CancellationToken.None);
        var gatewayPath = Path.Combine(fixture.Root, ".magpie", "gateway.json");

        fixture.Catalog.SetMagpieAddress("127.0.0.1:45678");
        await fixture.Catalog.ReloadAsync(installed.PluginKey, CancellationToken.None);
        File.Exists(gatewayPath).Should().BeTrue();
        var text = await File.ReadAllTextAsync(gatewayPath);
        JsonNode.Parse(text)!["addr"]!.GetValue<string>().Should().Be("127.0.0.1:45678");
        text.Should().NotContain("3425");

        fixture.Catalog.SetMagpieAddress(null);
        await fixture.Catalog.ReloadAsync(installed.PluginKey, CancellationToken.None);
        File.Exists(gatewayPath).Should().BeFalse();
    }

    [TestMethod]
    public async Task MagpieMarketListsUnsupportedKindsAndVerifiesArchiveBeforeLoading()
    {
        await using var fixture = new Fixture();
        var factory = new Mock<IHttpClientFactory>();
        using var handler = new MagpieRegistry();
        factory.Setup(c => c.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));
        using var market = new PluginReleaseService(factory.Object, fixture.Catalog);
        var listings = await market.MagpieMarketAsync("community", CancellationToken.None);
        listings.Select(item => item.Id).Should().Equal("magpie-alpha", "magpie-page-chat", "magpie-guard");
        listings[2].Unsupported.Should().Contain("中间件");
        Func<Task> middleware = () => market.InstallMagpieAsync(new("community", listings[2].Package), CancellationToken.None);
        await middleware.Should().ThrowAsync<InvalidOperationException>().WithMessage("*中间件*");
        var tagged = await market.MagpieMarketAsync("tagged", CancellationToken.None);
        tagged.Select(item => item.Kind).Should().Equal("tools", "middleware", "page", "privacy", "agent", "provider", "page");
        tagged[^1].Id.Should().Be("magpie-page-magpie-workbuddy-plus");
        tagged[^1].RequiresBackend.Should().BeTrue();
        tagged[0].Repository.Should().BeNull();
        tagged[2].Repository.Should().Be("team/overview");
        tagged[2].Package.Should().Be("@team/overview");
        listings[1].Unsupported.Should().BeNull();
        listings[1].RequiresBackend.Should().BeTrue();
        listings[1].PageOnly.Should().BeFalse();
        Func<Task> stale = () => market.InstallMagpieAsync(new("community", listings[0].Package, "0.1.0"), CancellationToken.None);
        await stale.Should().ThrowAsync<InvalidOperationException>().WithMessage("*版本已变更*");
        Func<Task> install = () => market.InstallMagpieAsync(new("community", listings[0].Package, "1.0.0", handler.Integrity), CancellationToken.None);
        await install.Should().ThrowAsync<InvalidDataException>().WithMessage("*SHA-512*");
        fixture.Catalog.All.Should().BeEmpty();
        handler.BadHash = false;
        handler.Archive = MagpieTar("package/../outside.js");
        await install.Should().ThrowAsync<InvalidDataException>().WithMessage("*非法路径*");
        if (MagpieBun.Status(null).ResolvedPath is not null)
        {
            handler.Archive = MagpieTar("package/index.mjs");
            await install();
            fixture.Catalog.Get("magpie-alpha")!.State.Should().Be("Active");
        }
    }

    [TestMethod]
    public async Task MagpieMarketAcceptsCatalogKindWhenManifestHasExtraCapabilities()
    {
        await using var fixture = new Fixture();
        var factory = new Mock<IHttpClientFactory>();
        using var handler = new MagpieRegistry { IncludeCompatibilityCases = true };
        factory.Setup(c => c.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));
        using var market = new PluginReleaseService(factory.Object, fixture.Catalog);
        var listings = await market.MagpieMarketAsync("community", CancellationToken.None);

        var page = listings.Single(item => item.Package == "@magpie-community/page-main");
        page.Kind.Should().Be("page");
        page.Id.Should().Be("magpie-page-main");
        page.Unsupported.Should().BeNull();
        page.ReadsUsage.Should().BeTrue();

        var tools = listings.Single(item => item.Package == "@magpie-community/magpie-magnific-api");
        tools.Kind.Should().Be("provider");
        tools.Id.Should().Be("magpie-magnific-api");
        tools.Unsupported.Should().BeNull();

        var service = listings.Single(item => item.Package == "@magpie-community/page-harnessweight");
        service.Kind.Should().Be("page");
        service.Unsupported.Should().BeNull();
        service.RequiresBackend.Should().BeTrue();
    }

    private static byte[] MagpieTar(string path)
    {
        using var stream = new MemoryStream();
        using var package = MagpieZip("alpha");
        using var zip = new ZipArchive(package, ZipArchiveMode.Read);
        using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, true))
        using (var writer = new TarWriter(gzip))
        {
            foreach (var entry in zip.Entries)
            {
                using var input = entry.Open();
                using var data = new MemoryStream();
                input.CopyTo(data);
                data.Position = 0;
                var name = entry.Name == "package.json" ? "package/package.json" : path;
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
            }
        }
        return stream.ToArray();
    }

    private sealed class MagpieRegistry : HttpMessageHandler
    {
        private const string Commit = "0123456789abcdef0123456789abcdef01234567";
        public byte[] Archive { get; set; } = [1, 2, 3];
        public bool BadHash { get; set; } = true;
        public bool IncludeCompatibilityCases { get; set; }
        public string Integrity => "sha512-" + Convert.ToBase64String(SHA512.HashData(BadHash ? Array.Empty<byte>() : Archive));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string name = "@magpie-community/alpha";
            const string page = "@magpie-community/page-chat";
            var gitPage = new { name = "@team/overview", version = "1.2.0", magpie = new { page = new { file = "page/index.html" } } };
            var dashboard = new
            {
                name = "magpie-workbuddy-tasks", version = "0.4.16", main = "./index.mjs",
                keywords = new[] { "opencode-plugin", "magpie-plugin" },
                magpie = new
                {
                    maxConcurrency = 1, permissions = Array.Empty<string>(),
                    page = new { file = "page/index.html", title = "WorkBuddy 任务" },
                    options = new { dashboardUrl = "", listenAddress = "", port = "" }
                }
            };
            var integrity = Integrity;
            var registryPlugins = new List<object>
            {
                new { package = name, providers = new List<string> { "alpha" } },
                new { package = page, kind = "page" },
                new { package = "@magpie-community/guard", kind = "middleware" },
                new { package = "@magpie-community/opencode-agy-cli-auth" }
            };
            var packages = new Dictionary<string, object>
            {
                [name] = Release(new { name, version = "1.0.0" }),
                [page] = Release(new
                {
                    name = page, version = "1.0.0", main = "./index.mjs",
                    keywords = PageKeywords,
                    magpie = new
                    {
                        page = new { file = "page/index.html", service = new { port = 3477, option = "port" } },
                        options = new { port = 3477 }
                    }
                })
            };
            if (IncludeCompatibilityCases)
            {
                registryPlugins.AddRange([
                    new { package = "@magpie-community/page-main", kind = "page" },
                    new { package = "@magpie-community/magpie-magnific-api", providers = new List<string> { "magnific" } },
                    new { package = "@magpie-community/page-harnessweight", kind = "page" }
                ]);
                packages["@magpie-community/page-main"] = Release(new
                {
                    name = "@magpie-community/page-main", version = "1.0.0", main = "./index.mjs",
                    keywords = PageKeywords,
                    magpie = new { page = new { file = "page/index.html" }, permissions = UsageDayPermissions }
                });
                packages["@magpie-community/magpie-magnific-api"] = Release(new
                {
                    name = "@magpie-community/magpie-magnific-api", version = "1.0.0", main = "./index.mjs",
                    keywords = ToolsKeywords
                });
                packages["@magpie-community/page-harnessweight"] = Release(new
                {
                    name = "@magpie-community/page-harnessweight", version = "1.0.0", main = "./index.mjs",
                    magpie = new { page = new { file = "page/index.html", service = new { port = 3496 } } }
                });
            }
            HttpContent content = request.RequestUri!.AbsoluteUri switch
            {
                "https://example.org/registry.json" or "https://raw.githubusercontent.com/magpie-community/plugins/main/registry.json" =>
                    JsonContent.Create(new { plugins = registryPlugins }),
                "https://usemagpie.ai/api/plugins/tagged" => JsonContent.Create(new
                {
                    version = 1,
                    plugins = new object[] {
                        new { package = "tools", spec = "tools", repo = "team/tools", toolKind = true },
                        new { package = "hooks", spec = "hooks", repo = "team/hooks", kind = "hooks" },
                        new { package = gitPage.name, spec = "github:team/overview", repo = "team/overview", kind = "page" },
                        new { package = "privacy", spec = "privacy", repo = "team/privacy", kind = "privacy" },
                        new { package = "agent", spec = "agent", repo = "team/agent", kind = "agent" },
                        new { package = "demo", spec = "demo", repo = "team/demo" },
                        new { package = "demo", spec = "demo", repo = "team/demo" },
                        new { package = "magpie-workbuddy-plus", spec = "magpie-workbuddy-plus", repo = "sabercomo/magpie-workbuddy-plus" },
                        new { package = "bad", spec = "github:team/different", repo = "team/bad" } }
                }),
                "https://raw.githubusercontent.com/magpie-community/plugins/dist/index.json" => JsonContent.Create(new { packages }),
                "https://raw.githubusercontent.com/magpie-community/plugins/dist/tgz/magpie-community-alpha-1.0.0.tgz" => new ByteArrayContent(Archive),
                "https://registry.npmjs.org/@magpie-community%2Falpha/1.0.0" or "https://registry.npmjs.org/@magpie-community%2Falpha/latest" =>
                    JsonContent.Create(new { name, version = "1.0.0", dist = new { integrity, tarball = "https://registry.npmjs.org/alpha/-/alpha.tgz" } }),
                "https://registry.npmjs.org/alpha/-/alpha.tgz" => new ByteArrayContent(Archive),
                "https://api.github.com/repos/team/overview/commits/HEAD" => JsonContent.Create(new { sha = Commit }),
                "https://api.github.com/repos/jichie/magpie-workbuddy-tasks/commits/HEAD" => JsonContent.Create(new { sha = Commit }),
                "https://raw.githubusercontent.com/jichie/magpie-workbuddy-tasks/" + Commit + "/package.json" => JsonContent.Create(dashboard),
                "https://codeload.github.com/jichie/magpie-workbuddy-tasks/zip/" + Commit => new StreamContent(Zip(new()
                {
                    ["tasks/package.json"] = JsonSerializer.SerializeToUtf8Bytes(dashboard),
                    ["tasks/page/index.html"] = "<main>Dashboard</main>"u8.ToArray(),
                    ["tasks/page/app.js"] = "magpie.ready"u8.ToArray(),
                    ["tasks/index.mjs"] = """
                        export const WorkBuddyTasksPlugin = async () => ({
                          tool: {
                            workbuddy_tasks_status: {
                              description: 'WorkBuddy tasks status',
                              args: {},
                              execute: async () => JSON.stringify({ backend: 'running', pid: process.pid })
                            }
                          }
                        })
                        """u8.ToArray(),
                    ["tasks/daemon.mjs"] = "export const running = true"u8.ToArray()
                })),
                "https://raw.githubusercontent.com/team/overview/" + Commit + "/package.json" => JsonContent.Create(gitPage),
                "https://codeload.github.com/team/overview/zip/" + Commit => new StreamContent(Zip(new()
                {
                    ["overview-source/package.json"] = JsonSerializer.SerializeToUtf8Bytes(gitPage),
                    ["overview-source/page/index.html"] = "<main>Overview</main>"u8.ToArray()
                })),
                _ => throw new InvalidOperationException("Unexpected download")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });

            object Release(object manifest) => new { latest = "1.0.0",
                versions = new Dictionary<string, object> { ["1.0.0"] = new { manifest, integrity, file = "tgz/magpie-community-alpha-1.0.0.tgz" } } };
        }
    }

    [TestMethod]
    public async Task MagpiePublicLoginWorksWithoutAdminSessionAndScopesAccount()
    {
        if (MagpieBun.Status(null).ResolvedPath is null) Assert.Inconclusive("Install Bun for Magpie login tests.");
        await using var fixture = new Fixture();
        using var zip = MagpieZip("demo", single: true);
        await fixture.Service.UploadAsync(zip, CancellationToken.None);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(fixture.Catalog);
        builder.Services.AddSingleton(new MagpieLoginSessionScope());
        MagpiePublicLoginEndpoints.AddRateLimiter(builder.Services);
        await using var app = builder.Build();
        app.UseRateLimiter();
        MagpiePublicLoginEndpoints.Map(app);
        await app.StartAsync();
        using var client = app.GetTestClient();

        var providers = await client.GetFromJsonAsync<JsonElement>("/api/magpie/login/providers");
        providers.GetArrayLength().Should().Be(1);
        providers[0].GetProperty("pluginKey").GetString().Should().Be("magpie-demo");
        providers[0].GetProperty("provider").GetString().Should().Be("demo");

        using var crossOrigin = new HttpRequestMessage(HttpMethod.Post, "/api/magpie/login/magpie-demo")
        {
            Content = JsonContent.Create(new { action = "methods", provider = "demo" })
        };
        crossOrigin.Headers.Add("Origin", "https://evil.example");
        (await client.SendAsync(crossOrigin)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var methods = await client.PostAsJsonAsync("/api/magpie/login/magpie-demo",
            new { action = "methods", provider = "demo" });
        methods.EnsureSuccessStatusCode();
        var methodRows = await methods.Content.ReadFromJsonAsync<JsonElement>();
        methodRows.GetArrayLength().Should().Be(1);
        methodRows[0].GetProperty("id").GetString().Should().Be("demo");
        methodRows[0].GetProperty("options").GetArrayLength().Should().Be(0);

        var key = Guid.NewGuid().ToString("N");
        using var login = await client.PostAsJsonAsync("/api/magpie/login/magpie-demo",
            new { action = "apiKey", provider = "demo", accountId = "spoofed", method = 0, key });
        login.EnsureSuccessStatusCode();
        var rawLogin = await login.Content.ReadAsStringAsync();
        rawLogin.Should().NotContain(key);
        using var linked = JsonDocument.Parse(rawLogin);
        linked.RootElement.EnumerateObject().Select(property => property.Name)
            .Should().BeEquivalentTo("linked", "provider", "label");
        linked.RootElement.GetProperty("linked").GetBoolean().Should().BeTrue();
        linked.RootElement.GetProperty("provider").GetString().Should().Be("demo");
        linked.RootElement.GetProperty("label").GetString().Should().NotBeNullOrWhiteSpace();
        fixture.Linked.Should().ContainSingle().Which.Platform.Should().Be("demo");
        fixture.Linked[0].Id.Should().NotBe("spoofed");

        using var authorize = await client.PostAsJsonAsync("/api/magpie/login/magpie-demo",
            new { action = "authorize", provider = "demo", method = 1 });
        authorize.EnsureSuccessStatusCode();
        var authorization = await authorize.Content.ReadFromJsonAsync<JsonElement>();
        var alias = authorization.GetProperty("session").GetString()!;
        alias.Should().MatchRegex("^[0-9a-f]{64}$");
        using var callback = await client.PostAsJsonAsync("/api/magpie/login/magpie-demo", new
        {
            action = "callback",
            provider = "demo",
            method = 1,
            session = alias,
            generation = authorization.GetProperty("generation").GetString(),
            code = JsonSerializer.Serialize(new { accountId = "Public User", uid = "public-1" })
        });
        callback.EnsureSuccessStatusCode();
        using var linkedOauth = JsonDocument.Parse(await callback.Content.ReadAsStringAsync());
        linkedOauth.RootElement.GetProperty("label").GetString().Should().Be("Public User");
        fixture.Linked.Should().ContainSingle().Which.Label.Should().Be("Public User");

        using var repeated = await client.PostAsJsonAsync("/api/magpie/login/magpie-demo",
            new { action = "methods", provider = "demo" });
        repeated.EnsureSuccessStatusCode();
    }

    [TestMethod]
    public async Task MagpieLoginPreservesOpenedAndActionablePluginErrors()
    {
        if (MagpieBun.Status(null).ResolvedPath is null) Assert.Inconclusive("Install Bun for Magpie login tests.");
        await using var fixture = new Fixture();
        using var zip = MagpieZip("demo");
        await fixture.Service.UploadAsync(zip, CancellationToken.None);
        const string plugin = "magpie-demo";

        var authorization = JsonSerializer.SerializeToElement(await fixture.Catalog.MagpieLoginAsync(
            plugin, new("authorize", "demo", Method: 3), CancellationToken.None));
        authorization.GetProperty("method").GetString().Should().Be("auto");
        authorization.GetProperty("url").GetString().Should().Be("https://login.test/auto");
        authorization.GetProperty("instructions").GetString().Should().Contain("自动继续");
        authorization.GetProperty("opened").GetBoolean().Should().BeTrue();

        var linked = JsonSerializer.SerializeToElement(await fixture.Catalog.MagpieLoginAsync(
            plugin, new("callback", "demo", Method: 3,
                Generation: authorization.GetProperty("generation").GetString(),
                Session: authorization.GetProperty("session").GetString()), CancellationToken.None));
        linked.GetProperty("label").GetString().Should().Be("Auto User");
        fixture.Linked.Should().ContainSingle().Which.Label.Should().Be("Auto User");

        Func<Task> missingBrowser = () =>
            fixture.Catalog.MagpieLoginAsync(plugin, new("authorize", "demo", Method: 4), CancellationToken.None);
        await missingBrowser.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*未检测到本机 Chrome 或 Edge*");

        var rejected = JsonSerializer.SerializeToElement(await fixture.Catalog.MagpieLoginAsync(
            plugin, new("authorize", "demo", Method: 5), CancellationToken.None));
        Func<Task> rejectedCallback = () => fixture.Catalog.MagpieLoginAsync(
            plugin, new("callback", "demo", Method: 5,
                Generation: rejected.GetProperty("generation").GetString(),
                Session: rejected.GetProperty("session").GetString()), CancellationToken.None);
        await rejectedCallback.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*登录页拒绝了该账号*");
    }

    [TestMethod]
    public async Task MagpiePublicLoginIsRateLimitedPerClient()
    {
        await using var fixture = new Fixture();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(fixture.Catalog);
        builder.Services.AddSingleton(new MagpieLoginSessionScope());
        MagpiePublicLoginEndpoints.AddRateLimiter(builder.Services);
        await using var app = builder.Build();
        app.UseRateLimiter();
        MagpiePublicLoginEndpoints.Map(app);
        await app.StartAsync();
        using var client = app.GetTestClient();

        for (var attempt = 0; attempt < 30; attempt++)
        {
            using var response = await client.PostAsJsonAsync("/api/magpie/login/magpie-demo", new { action = "methods" });
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        using var limited = await client.PostAsJsonAsync("/api/magpie/login/magpie-demo", new { action = "methods" });
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [TestMethod]
    public async Task MagpieApiLoginPersistsCompleteAuthButExposesOnlyIdentityAndReusesSingleAccount()
    {
        if (MagpieBun.Status(null).ResolvedPath is null) Assert.Inconclusive("Install Bun for Magpie login tests.");
        await using var fixture = new Fixture();
        using var zip = MagpieZip("demo", single: true);
        var token = CancellationToken.None;
        await fixture.Service.UploadAsync(zip, token);
        var key = Guid.NewGuid().ToString("N");
        async Task<Dictionary<string, object?>> Login(object identity, string expected)
        {
            var inputs = new Dictionary<string, string> { ["identity"] = JsonSerializer.Serialize(identity) };
            await fixture.Catalog.MagpieLoginAsync("magpie-demo", new("apiKey", "demo", Method: 2, Inputs: inputs, Key: key), token);
            var account = fixture.Linked.Single();
            account.Label.Should().Be(expected);
            var stored = (MagpieCredential)account.Credential;
            var encoded = CredentialCodec.Encode(stored);
            var restored = (MagpieCredential)CredentialCodec.Decode(encoded.Kind, encoded.Json, account.Id);
            restored.Auth.GetProperty("key").GetString().Should().Be(key);
            JsonSerializer.Serialize(stored).Should().NotContain(key);
            var fields = MagpieAccounts.Summary(restored);
            fields["authType"].Should().Be("api");
            fields.Values.Should().NotContain(key);
            fields.Keys.Should().OnlyContain(k => k == "refreshSupported" || k == "authType" || k == "hint" || k == "accountId" || k == "uid");
            return fields;
        }

        var named = await Login(new { accountId = "Tabbit demo", metadata = new { userId = 42, apiKey = key } }, "Tabbit demo");
        named["uid"].Should().Be("42");
        var email = await Login(new { accountId = "  ", metadata = new { email = "demo@example.org" } }, "demo@example.org");
        email.Should().NotContainKey("uid");
        await Login(new { metadata = new { username = "demo-user" } }, "demo-user");
        await Login(new { metadata = new { accountId = "legacy-name" } }, "legacy-name");
        await Login(new { uid = 123 }, "123");
        var masked = await Login(new { accountId = key, metadata = new { username = key } }, "API Key ····" + key[^4..]);
        masked.Should().NotContainKey("accountId");
    }

    [TestMethod]
    public async Task MagpieRefreshAndExplicitReauthorizationKeepTheHostAccountAndPersistExpiry()
    {
        if (MagpieBun.Status(null).ResolvedPath is null) Assert.Inconclusive("Install Bun for Magpie login tests.");
        await using var fixture = new Fixture();
        using var zip = MagpieZip("renew");
        var token = CancellationToken.None;
        await fixture.Service.UploadAsync(zip, token);
        const string plugin = "magpie-renew";
        var login = JsonSerializer.SerializeToElement(await fixture.Catalog.MagpieLoginAsync(plugin,
            new("authorize", "renew", Method: 1), token));
        await fixture.Catalog.MagpieLoginAsync(plugin, new("callback", "renew", Method: 1,
            Generation: login.GetProperty("generation").GetString(), Session: login.GetProperty("session").GetString(),
            Code: JsonSerializer.Serialize(new { accountId = "demo", expires = 1, enterpriseId = "team" })), token);
        var account = fixture.Linked.Single();
        var terminal = fixture.Platforms.Get("renew")!.Terminal;
        var originalId = account.Id;
        account.ExpiresAt.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(1));
        var checks = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => terminal.ValidateCredentialAsync(account.Credential, token)));
        checks.Should().OnlyContain(result => result.Success);
        account.CredentialVersion.Should().Be(2);
        account.ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow);
        var afterRefresh = ((MagpieCredential)account.Credential).Auth;
        afterRefresh.GetProperty("renewed").GetBoolean().Should().BeTrue();
        afterRefresh.GetProperty("enterpriseId").GetString().Should().Be("team");
        account.Status.State = ResourceState.Disabled;
        await fixture.Catalog.SyncMagpieAccountAsync(account, token);
        (await terminal.ValidateCredentialAsync(account.Credential, token)).Success.Should().BeFalse();
        await fixture.Catalog.MagpieLoginAsync(plugin, new("apiKey", "renew", Key: Guid.NewGuid().ToString("N"), AccountId: originalId), token);
        fixture.Linked.Should().ContainSingle().Which.Id.Should().Be(originalId);
        account.Status.State.Should().Be(ResourceState.Disabled);
        account.ExpiresAt.Should().BeNull();
        account.CredentialVersion.Should().Be(3);
        ((MagpieCredential)account.Credential).Auth.GetProperty("type").GetString().Should().Be("api");
        account.Status.State = ResourceState.Active;
        await fixture.Catalog.SyncMagpieAccountAsync(account, token);
        (await terminal.ValidateCredentialAsync(account.Credential, token)).Success.Should().BeTrue();
    }

    [TestMethod]
    public async Task MagpieMigratesLinkedAccountsOnceAndRoutesByHostIdAfterReload()
    {
        if (MagpieBun.Status(null).ResolvedPath is null) Assert.Inconclusive("Install Bun for Magpie login tests.");
        await using var fixture = new Fixture();
        using var zip = MagpieZip("workbuddy");
        var token = CancellationToken.None;
        await fixture.Service.UploadAsync(zip, token);
        const string plugin = "magpie-workbuddy";
        async Task<string> Login(string name, string team)
        {
            var login = JsonSerializer.SerializeToElement(await fixture.Catalog.MagpieLoginAsync(plugin,
                new("authorize", "workbuddy", Method: 1), token));
            var result = await fixture.Catalog.MagpieLoginAsync(plugin, new("callback", "workbuddy", Method: 1,
                Generation: login.GetProperty("generation").GetString(), Session: login.GetProperty("session").GetString(),
                Code: JsonSerializer.Serialize(new { accountId = name, uid = "user-1", enterpriseId = team })), token);
            return JsonSerializer.SerializeToElement(result).GetProperty("label").GetString()!;
        }

        (await Login("测试用户", "team-a")).Should().Be("测试用户");
        var account = fixture.Linked.Single();
        var auth = Path.Combine(fixture.Root, ".magpie", "plugin-auth.json");
        File.Exists(auth).Should().BeFalse();
        var stored = (MagpieCredential)account.Credential;
        var fields = MagpieAccounts.Summary(stored);
        fields.Keys.Should().BeEquivalentTo("refreshSupported", "authType", "accountId", "uid");
        fields["refreshSupported"].Should().Be(true);
        fields["authType"].Should().Be("oauth");
        fields["accountId"].Should().Be("测试用户");
        fields["uid"].Should().Be("user-1");

        var legacy = JsonSerializer.Serialize(new Dictionary<string, JsonElement> { ["workbuddy"] = stored.Auth, ["workbuddy#deleted"] = stored.Auth });
        await File.WriteAllTextAsync(auth, legacy);
        account.Label = "workbuddy";
        account.Credential = new CustomCredential(new Dictionary<string, string?> { ["magpieAccount"] = "workbuddy" });
        await fixture.Catalog.ReloadAsync(plugin);
        account.Label.Should().Be("测试用户");
        MagpieAccounts.Summary((MagpieCredential)account.Credential).Should().BeEquivalentTo(fields);
        ((MagpieCredential)account.Credential).Auth.GetProperty("enterpriseId").GetString().Should().Be("team-a");

        account.Label = "开发组";
        (await Login("新昵称", "team-a")).Should().Be("开发组");
        fixture.Linked.Should().ContainSingle();
        MagpieAccounts.Summary((MagpieCredential)account.Credential)["accountId"].Should().Be("新昵称");
        (await Login("新昵称", "team-b")).Should().Be("新昵称");
        fixture.Linked.Should().HaveCount(2);
        ((MagpieCredential)fixture.Linked[1].Credential).RouterAccountId.Should().Be(fixture.Linked[1].Id);
        (await File.ReadAllTextAsync(auth)).Should().Be(legacy);
        File.Move(auth, auth + ".offline");
        await fixture.Catalog.ReloadAsync(plugin);
        await using var http = new PluginHttpClient(_ => Task.FromResult<PluginProxyBinding?>(null), new HttpClient());
        foreach (var linked in fixture.Linked)
        {
            var response = await fixture.Platforms.Get("workbuddy")!.Terminal.InvokeAsync(new PluginAttemptContext
            {
                Account = linked, PlatformName = "workbuddy", PluginKey = plugin, HttpClient = http,
                Request = new AdapterRequest { Model = "model", OriginalBody = JsonSerializer.SerializeToElement(new { model = "model" }) },
                CancellationToken = token
            });
            Encoding.UTF8.GetString(response.Response.RawContent!).Should().Be(linked == account ? "team-a" : "team-b");
        }
        fixture.Linked.RemoveAt(1);
        await fixture.Catalog.ReloadAsync(plugin);
        fixture.Linked.Should().ContainSingle().Which.Label.Should().Be("开发组");
        File.Move(auth + ".offline", auth);
        fixture.Linked.Clear();
        await fixture.Catalog.ReloadAsync(plugin);
        fixture.Linked.Should().BeEmpty();
        (await fixture.Platforms.Get("workbuddy")!.Terminal.ValidateCredentialAsync(account.Credential, token)).Success.Should().BeFalse();
    }

    [TestMethod]
    public async Task MagpieAggregatesReasoningSignaturesAndToolArguments()
    {
        var messages = """
            data: {"type":"content_block_delta","index":0,"delta":{"thinking":"思考"}}

            data: {"type":"content_block_delta","index":0,"delta":{"signature":"signature"}}

            data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"call","name":"test","input":{}}}

            data: {"type":"content_block_delta","index":1,"delta":{"partial_json":"{"}}

            data: {"type":"content_block_delta","index":1,"delta":{"partial_json":"}"}}

            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"}}

            data: {"type":"message_stop"}


            """u8.ToArray();
        using var messageStream = new MemoryStream(messages);
        var result = await MagpieCompletion.ReadAsync(messageStream, new() { Endpoint = "/v1/messages" }, TimeSpan.FromSeconds(5), CancellationToken.None);
        result.ReasoningSignature.Should().Be("signature");
        result.ReasoningContent.Should().Be("思考");
        result.ToolCalls.Should().ContainSingle().Which.Should().Be(new AdapterToolCall(1, "call", "test", "{}"));

        var chat = """
            data: {"choices":[{"delta":{"reasoning":"思考","tool_calls":[{"index":0,"id":"call","function":{"name":"test","arguments":"{"}}]}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"}"}}]},"finish_reason":"tool_calls"}]}

            data: [DONE]


            """u8.ToArray();
        using var chatStream = new MemoryStream(chat);
        result = await MagpieCompletion.ReadAsync(chatStream, new(), TimeSpan.FromSeconds(5), CancellationToken.None);
        result.ReasoningContent.Should().Be("思考");
        result.ToolCalls.Should().ContainSingle().Which.Should().Be(new AdapterToolCall(0, "call", "test", "{}"));
    }

    [TestMethod]
    public async Task MagpieWorkBuddyStreamsUpstreamAndReturnsJsonToTestWindow()
    {
        if (MagpieBun.Status(null).ResolvedPath is null) Assert.Inconclusive("Install Bun to run the integration test.");
        await using var fixture = new Fixture();
        using var zip = Zip(new()
        {
            ["package.json"] = JsonSerializer.SerializeToUtf8Bytes(new { name = "@magpie-community/opencode-workbuddy-auth", version = "0.2.92", main = "./index.mjs" }),
            ["index.mjs"] = """
                export const Plugin = async () => ({
                  config: async cfg => {
                    cfg.provider.workbuddy = { name: 'WorkBuddy', api: 'https://test.invalid/v2', npm: '@ai-sdk/openai-compatible',
                      models: { chat: {name:'Chat'}, native: {name:'Native', provider:{npm:'@ai-sdk/anthropic',api:'https://test.invalid/v1'}} } }
                  },
                  auth: { provider: 'workbuddy', methods: [{type:'api',label:'Key'}], loader: async () => ({
                    baseURL:'', fetch: async (url, init) => {
                      const body = JSON.parse(init.body)
                      const native = body.model === 'native'
                      const path = native ? '/v1/messages' : '/v2/chat/completions'
                      if (!body.stream || url !== 'https://test.invalid' + path || !body.messages?.length ||
                          (native && (!body.max_tokens || !init.headers.get('anthropic-version'))))
                        return Response.json({error:'请求内容不合法'}, {status:400})
                      const content = body.messages[0].content
                      const prompt = Array.isArray(content) ? content.map(part => part.text ?? '').join('') : content
                      if (prompt === 'forbidden') return Response.json({error:'forbidden'}, {status:403})
                      const frames = native ? [
                        {type:'message_start', message:{usage:{input_tokens:2}}},
                        {type:'content_block_start', index:0, content_block:{type:'text',text:''}},
                        {type:'content_block_delta', index:0, delta:{type:'text_delta',text:'回答'}},
                        {type:'content_block_stop', index:0},
                        {type:'message_delta', delta:{stop_reason:'end_turn'}, usage:{output_tokens:3}},
                        {type:'message_stop'}
                      ] : [
                        {choices:[{index:0,delta:{content:'回',tool_calls:[]},finish_reason:''}]},
                        {choices:[{index:0,delta:{content:'答'},finish_reason:'stop'}]},
                        {choices:[],usage:{prompt_tokens:2,completion_tokens:3,total_tokens:5}},
                        '[DONE]'
                      ]
                      if (prompt === 'truncated') frames.length = 1
                      if (prompt === 'error') frames.splice(1, 0, {type:'error',error:{message:'failed'}})
                      const events = frames.map(f => 'data: ' + (typeof f === 'string' ? f : JSON.stringify(f)) + '\r\n\r\n')
                      return new Response(events.join(''), {headers:{'content-type':'text/event-stream; charset=utf-8'}})
                    }
                  }) }
                })
                """u8.ToArray()
        });
        var token = CancellationToken.None;
        var plugin = await fixture.Service.UploadAsync(zip, token);
        await fixture.Catalog.MagpieLoginAsync(plugin.PluginKey, new("apiKey", "workbuddy", Key: Guid.NewGuid().ToString("N")), token);
        var terminal = fixture.Platforms.Get("workbuddy")!.Terminal;
        var models = await terminal.GetModelsAsync(new(), token);
        models.Single(m => m.Id == "native").PreferredEndpoint.Should().Be("/v1/messages");
        models.Single(m => m.Id == "chat").PreferredEndpoint.Should().Be("/v1/chat/completions");
        await using var http = new PluginHttpClient(_ => Task.FromResult<PluginProxyBinding?>(null), new HttpClient());
        async Task<AdapterResponse> Send(string model, TestEndpoint endpoint, string prompt = "你好", bool stream = false)
        {
            Dictionary<string, object> payload = endpoint == TestEndpoint.Responses
                ? new() { ["model"] = "workbuddy/" + model, ["stream"] = stream, ["input"] = prompt }
                : new()
                {
                    ["model"] = "workbuddy/" + model, ["stream"] = stream,
                    ["messages"] = new[] { new { role = "user", content = prompt } }
                };
            if (endpoint == TestEndpoint.AnthropicMessages) payload["max_tokens"] = 1024;
            var request = RequestParser.Parse(JsonSerializer.SerializeToElement(payload), endpoint);
            request.Model = model;
            var result = await terminal.InvokeAsync(new PluginAttemptContext
            {
                Account = fixture.Linked.Single(), PlatformName = "workbuddy", PluginKey = plugin.PluginKey,
                Request = request, HttpClient = http, CancellationToken = token
            });
            return result.Response;
        }
        async Task<(int Status, string Body, string? ContentType)> Write(AdapterResponse response, TestEndpoint endpoint)
        {
            var context = new DefaultHttpContext();
            using var buffer = new MemoryStream();
            context.Response.Body = buffer;
            await ProtocolResponseWriter.WriteAsync(context, response, endpoint, response.Completion?.Model ?? "fallback", token);
            return (context.Response.StatusCode, Encoding.UTF8.GetString(buffer.ToArray()), context.Response.ContentType);
        }

        foreach (var (model, endpoint) in new[] { ("chat", TestEndpoint.ChatCompletions), ("native", TestEndpoint.AnthropicMessages) })
        {
            var response = await Send(model, endpoint);
            response.StatusCode.Should().Be(200);
            response.IsStreaming.Should().BeFalse();
            var context = new DefaultHttpContext();
            using var buffer = new MemoryStream();
            context.Response.Body = buffer;
            await ProtocolResponseWriter.WriteAsync(context, response, endpoint, model, token);
            var json = JsonSerializer.Deserialize<JsonElement>(buffer.ToArray());
            var text = model == "native" ? json.GetProperty("content")[0].GetProperty("text")
                : json.GetProperty("choices")[0].GetProperty("message").GetProperty("content");
            text.GetString().Should().Be("回答");
            response.Usage.Should().Be(new Usage(2, 3, 5));
            (await Send(model, endpoint, "truncated")).StatusCode.Should().Be(502);
            (await Send(model, endpoint, "error")).StatusCode.Should().Be(502);
            (await Send(model, endpoint, "forbidden")).StatusCode.Should().Be(403);
        }

        var crossChat = await Send("native", TestEndpoint.ChatCompletions);
        crossChat.StatusCode.Should().Be(200);
        crossChat.IsRawPassthrough.Should().BeFalse();
        crossChat.Completion.Should().NotBeNull();
        var crossChatJson = await Write(crossChat, TestEndpoint.ChatCompletions);
        JsonSerializer.Deserialize<JsonElement>(crossChatJson.Body)
            .GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString().Should().Be("回答");
        crossChatJson.Body.Should().Contain("\"usage\"");
        (await Send("native", TestEndpoint.ChatCompletions, "truncated")).StatusCode.Should().Be(502);
        (await Send("native", TestEndpoint.ChatCompletions, "error")).StatusCode.Should().Be(502);
        var crossForbidden = await Send("native", TestEndpoint.ChatCompletions, "forbidden");
        crossForbidden.StatusCode.Should().Be(403);
        crossForbidden.Error.Should().Contain("forbidden");

        var crossResponses = await Send("native", TestEndpoint.Responses);
        crossResponses.StatusCode.Should().Be(200);
        crossResponses.IsRawPassthrough.Should().BeFalse();
        var responsesJson = await Write(crossResponses, TestEndpoint.Responses);
        JsonSerializer.Deserialize<JsonElement>(responsesJson.Body)
            .GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString().Should().Be("回答");

        var crossStream = await Send("native", TestEndpoint.ChatCompletions, stream: true);
        crossStream.IsStreaming.Should().BeTrue();
        crossStream.IsRawPassthrough.Should().BeFalse();
        var crossStreamWire = await Write(crossStream, TestEndpoint.ChatCompletions);
        crossStreamWire.ContentType.Should().StartWith("text/event-stream");
        crossStreamWire.Body.Should().Contain("\"content\":\"\\u56DE\\u7B54\"").And.EndWith("data: [DONE]\n\n");

        var crossResponsesStream = await Send("native", TestEndpoint.Responses, stream: true);
        var responsesStreamWire = await Write(crossResponsesStream, TestEndpoint.Responses);
        responsesStreamWire.Body.Should().Contain("response.completed").And.Contain("\"delta\":\"\\u56DE\\u7B54\"");

        var streamed = await Send("chat", TestEndpoint.ChatCompletions, stream: true);
        await using (streamed.Lifetime!)
        {
            streamed.IsStreaming.Should().BeTrue();
            var raw = new StringBuilder();
            await foreach (var part in streamed.RawStream!) raw.Append(Encoding.UTF8.GetString(part.Span));
            raw.ToString().Should().EndWith("data: [DONE]\r\n\r\n");
        }
    }

    [TestMethod]
    public async Task MagpieOpencodeZenFreeConvertsResponsesAndMessagesToChat()
    {
        if (MagpieBun.Status(null).ResolvedPath is null) Assert.Inconclusive("Install Bun to run the integration test.");
        await using var fixture = new Fixture();
        using var zip = Zip(new()
        {
            ["package.json"] = JsonSerializer.SerializeToUtf8Bytes(new { name = "@magpie-community/opencode-zen-free-auth", version = "0.1.42", main = "./index.mjs" }),
            ["index.mjs"] = """
                export const Plugin = async () => ({
                  config: async cfg => {
                    cfg.provider['opencode-zen-free'] = { name: 'OpenCode Zen Free', api: 'https://test.invalid/v1', npm: '@ai-sdk/openai-compatible',
                      models: { 'chat-only': { name: 'Chat Only' } } }
                  },
                  auth: { provider: 'opencode-zen-free', methods: [{type:'api',label:'Key'}], loader: async () => ({
                    baseURL: 'https://test.invalid/v1', fetch: async (url, init) => {
                      const body = JSON.parse(init.body)
                      if (!url.endsWith('/chat/completions'))
                        throw new Error('Model is not an available free model for this protocol. Refresh the model list.')
                      if (!body.messages?.length || body.input !== undefined)
                        return Response.json({error:'请求内容不合法'}, {status:400})
                      if (body.stream) {
                        const frames = [
                          {choices:[{index:0,delta:{content:'回'},finish_reason:''}]},
                          {choices:[{index:0,delta:{content:'答'},finish_reason:'stop'}]},
                          {choices:[],usage:{prompt_tokens:2,completion_tokens:3,total_tokens:5}},
                          '[DONE]'
                        ]
                        const events = frames.map(f => 'data: ' + (typeof f === 'string' ? f : JSON.stringify(f)) + '\r\n\r\n')
                        return new Response(events.join(''), {headers:{'content-type':'text/event-stream; charset=utf-8'}})
                      }
                      return Response.json({
                        id:'chatcmpl-test', object:'chat.completion', created:1, model:body.model,
                        native_field:'kept',
                        choices:[{index:0,message:{role:'assistant',content:'回答'},finish_reason:'stop'}],
                        usage:{prompt_tokens:2,completion_tokens:3,total_tokens:5}
                      })
                    }
                  }) }
                })
                """u8.ToArray()
        });
        var token = CancellationToken.None;
        var plugin = await fixture.Service.UploadAsync(zip, token);
        await fixture.Catalog.MagpieLoginAsync(plugin.PluginKey, new("apiKey", "opencode-zen-free", Key: Guid.NewGuid().ToString("N")), token);
        var terminal = fixture.Platforms.Get("opencode-zen-free")!.Terminal;
        await using var http = new PluginHttpClient(_ => Task.FromResult<PluginProxyBinding?>(null), new HttpClient());
        async Task<AdapterResponse> Send(TestEndpoint endpoint, bool stream = false)
        {
            JsonElement payload = endpoint switch
            {
                TestEndpoint.Responses => JsonSerializer.SerializeToElement(new { model = "chat-only", input = "hi", stream }),
                TestEndpoint.AnthropicMessages => JsonSerializer.SerializeToElement(new
                {
                    model = "chat-only", max_tokens = 512, stream,
                    messages = new[] { new { role = "user", content = "hi" } }
                }),
                _ => JsonSerializer.SerializeToElement(new
                {
                    model = "chat-only", stream,
                    messages = new[] { new { role = "user", content = "hi" } }
                })
            };
            var request = RequestParser.Parse(payload, endpoint);
            request.Model = "chat-only";
            var result = await terminal.InvokeAsync(new PluginAttemptContext
            {
                Account = fixture.Linked.Single(), PlatformName = "opencode-zen-free", PluginKey = plugin.PluginKey,
                Request = request, HttpClient = http, CancellationToken = token
            });
            return result.Response;
        }
        async Task<(int Status, string Body)> Write(AdapterResponse response, TestEndpoint endpoint)
        {
            var context = new DefaultHttpContext();
            using var buffer = new MemoryStream();
            context.Response.Body = buffer;
            await ProtocolResponseWriter.WriteAsync(context, response, endpoint, "chat-only", token);
            return (context.Response.StatusCode, Encoding.UTF8.GetString(buffer.ToArray()));
        }

        var responses = await Send(TestEndpoint.Responses);
        responses.StatusCode.Should().Be(200);
        responses.IsRawPassthrough.Should().BeFalse();
        var responsesWire = await Write(responses, TestEndpoint.Responses);
        var responsesJson = JsonSerializer.Deserialize<JsonElement>(responsesWire.Body);
        responsesJson.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString().Should().Be("回答");
        responsesJson.GetProperty("usage").GetProperty("total_tokens").GetInt32().Should().Be(5);

        var responsesStream = await Send(TestEndpoint.Responses, stream: true);
        var responsesStreamWire = await Write(responsesStream, TestEndpoint.Responses);
        responsesStreamWire.Body.Should().Contain("response.completed")
            .And.Contain("\"delta\":\"\\u56DE\"").And.Contain("\"delta\":\"\\u7B54\"");

        var messages = await Send(TestEndpoint.AnthropicMessages);
        messages.StatusCode.Should().Be(200);
        messages.IsRawPassthrough.Should().BeFalse();
        var messagesWire = await Write(messages, TestEndpoint.AnthropicMessages);
        JsonSerializer.Deserialize<JsonElement>(messagesWire.Body)
            .GetProperty("content")[0].GetProperty("text").GetString().Should().Be("回答");

        var native = await Send(TestEndpoint.ChatCompletions);
        native.StatusCode.Should().Be(200);
        native.IsRawPassthrough.Should().BeTrue();
        Encoding.UTF8.GetString(native.RawContent!).Should().Contain("native_field").And.Contain("回答");
    }

    [TestMethod]
    public async Task MagpieAuthCheckinWritesWorkBuddyLedgerAndRunsOncePerBeijingDay()
    {
        if (MagpieBun.Status(null).ResolvedPath is null) Assert.Inconclusive("Install Bun to run the integration test.");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [MagpieCheckinSchedule.ConfigKey] = "08:30"
        }).Build();
        await using var fixture = new Fixture(configuration: configuration);
        using var zip = Zip(new()
        {
            ["package.json"] = JsonSerializer.SerializeToUtf8Bytes(new { name = "@magpie-community/opencode-workbuddy-auth", version = "0.2.92", main = "./index.mjs" }),
            ["index.mjs"] = """
                let calls = 0
                export const Plugin = async () => ({
                  config: async cfg => {
                    cfg.provider.workbuddy = { name: 'WorkBuddy', api: 'https://test.invalid/v2', npm: '@ai-sdk/openai-compatible',
                      models: { chat: { name: 'Chat' } } }
                  },
                  auth: { provider: 'workbuddy', methods: [{ type: 'api', label: 'Key' }],
                    loader: async () => ({ baseURL: '', fetch: async () => Response.json({}) }),
                    async checkin(getAuth) {
                      calls += 1
                      const auth = await getAuth()
                      return { outcome: 'claimed', credit: 100 + calls, streak: calls, message: 'ok:' + auth.key }
                    }
                  }
                })
                """u8.ToArray()
        });
        var token = CancellationToken.None;
        var plugin = await fixture.Service.UploadAsync(zip, token);
        await fixture.Catalog.MagpieLoginAsync(plugin.PluginKey, new("apiKey", "workbuddy", Key: Guid.NewGuid().ToString("N")), token);
        var account = fixture.Linked.Single();
        await fixture.Catalog.SetMagpieCheckinAsync(plugin.PluginKey, "workbuddy", true, token);

        var dataRoot = Path.Combine(fixture.Root, ".magpie");
        var settings = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dataRoot, "settings.json"), token))!.AsObject();
        settings["workbuddyCheckin"]!.GetValue<bool>().Should().BeTrue();
        settings["pluginCheckins"]!["workbuddy"]!.GetValue<bool>().Should().BeTrue();

        var manual = await fixture.Catalog.RunMagpieCheckinAsync(plugin.PluginKey, "workbuddy", null, token);
        var results = manual["results"]!.AsArray();
        results.Should().ContainSingle();
        var record = results[0]!["record"]!.AsObject();
        record["outcome"]!.GetValue<string>().Should().Be("claimed");
        record["credit"]!.GetValue<double>().Should().Be(101);
        record["streak"]!.GetValue<int>().Should().Be(1);
        record["msg"]!.GetValue<string>().Should().StartWith("ok:");
        fixture.TaskLogs.Should().ContainSingle();
        var manualLog = fixture.TaskLogs[0];
        manualLog.PluginKey.Should().Be(plugin.PluginKey);
        manualLog.Platform.Should().Be("workbuddy");
        manualLog.TaskName.Should().Be("magpie-checkin");
        manualLog.AccountId.Should().Be(account.Id);
        manualLog.Status.Should().Be("Success");
        manualLog.Message.Should().Contain("签到成功").And.Contain("+101");
        manualLog.Error.Should().BeNull();
        manualLog.FinishedAt.Should().NotBeNull();
        manualLog.DurationMs.Should().BeGreaterThanOrEqualTo(0);
        using (var details = JsonDocument.Parse(manualLog.DetailsJson!))
        {
            details.RootElement.GetProperty("trigger").GetString().Should().Be("manual");
            details.RootElement.GetProperty("outcome").GetString().Should().Be("claimed");
            details.RootElement.GetProperty("credit").GetDouble().Should().Be(101);
        }

        var ledgerPath = Path.Combine(dataRoot, "plugin-checkin.json");
        var ledger = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath, token))!.AsObject();
        var key = "workbuddy|workbuddy#" + account.Id;
        var entry = ledger[key]!.AsObject();
        entry["day"]!.GetValue<string>().Should().Be(MagpieCheckinStore.BeijingDate(DateTimeOffset.UtcNow));
        entry["outcome"]!.GetValue<string>().Should().Be("claimed");
        entry["credit"]!.GetValue<double>().Should().Be(101);
        entry.ContainsKey("until").Should().BeFalse();

        var utcNow = DateTimeOffset.UtcNow;
        var beijingNow = utcNow.ToOffset(TimeSpan.FromHours(8));
        var checkinStart = new DateTimeOffset(beijingNow.Date.AddHours(8).AddMinutes(30), TimeSpan.FromHours(8));
        var autoTime = beijingNow >= checkinStart ? utcNow : checkinStart.ToUniversalTime();
        await fixture.Catalog.RunDueMagpieCheckinsAsync(token, autoTime);
        var afterDue = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath, token))!.AsObject();
        afterDue[key]!["credit"]!.GetValue<double>().Should().Be(101);
        fixture.TaskLogs.Should().ContainSingle("当天已签到的账号不会被后台重复记录");

        var listed = await fixture.Catalog.MagpieCheckinProvidersAsync(token);
        var provider = listed["providers"]!.AsArray().OfType<JsonObject>()
            .Single(row => row["provider"]!.GetValue<string>() == "workbuddy");
        provider["enabled"]!.GetValue<bool>().Should().BeTrue();
        var accountRow = provider["accounts"]!.AsArray().OfType<JsonObject>().Single();
        accountRow["accountId"]!.GetValue<string>().Should().Be(account.Id);
        accountRow["record"]!["credit"]!.GetValue<double>().Should().Be(101);

        var repeated = await fixture.Catalog.RunMagpieCheckinAsync(plugin.PluginKey, "workbuddy", null, token);
        repeated["results"]![0]!["record"]!["credit"]!.GetValue<double>().Should().Be(101,
            "当天已领取的账号手动签到不再重复请求插件");
        fixture.TaskLogs.Should().HaveCount(2);
        fixture.TaskLogs[1].Status.Should().Be("Skipped");
        fixture.TaskLogs[1].Message.Should().Contain("今日已签到");

        entry["day"] = "2000-01-01";
        await File.WriteAllTextAsync(ledgerPath, ledger.ToJsonString(), token);
        var beforeStart = checkinStart.AddMinutes(-1).ToUniversalTime();
        await fixture.Catalog.RunDueMagpieCheckinsAsync(token, beforeStart);
        fixture.TaskLogs.Should().HaveCount(2, "配置的北京时间 08:30 前不执行自动签到");
        var waiting = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath, token))!.AsObject();
        waiting[key]!["day"]!.GetValue<string>().Should().Be("2000-01-01");
        await fixture.Catalog.RunDueMagpieCheckinsAsync(token, autoTime);
        var nextDay = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath, token))!.AsObject();
        nextDay[key]!["credit"]!.GetValue<double>().Should().Be(102);
        nextDay[key]!["day"]!.GetValue<string>().Should().Be(MagpieCheckinStore.BeijingDate(utcNow));
        fixture.TaskLogs.Should().HaveCount(3);
        var automaticLog = fixture.TaskLogs[2];
        automaticLog.Status.Should().Be("Success");
        automaticLog.Message.Should().Contain("+102");
        using var automaticDetails = JsonDocument.Parse(automaticLog.DetailsJson!);
        automaticDetails.RootElement.GetProperty("trigger").GetString().Should().Be("automatic");
    }

    [TestMethod]
    public async Task MagpieSharesBunAndPreservesInFlightStreamAndPreviousVersion()
    {
        if (MagpieBun.Status(null).ResolvedPath is null)
            Assert.Inconclusive("Install Bun or set ROUTER2API_MAGPIE_BUN to run the Bun integration test.");
        await using var fixture = new Fixture();
        using var first = MagpieZip("alpha");
        using var second = MagpieZip("beta");
        await fixture.Service.UploadAsync(first, CancellationToken.None);
        await fixture.Service.UploadAsync(second, CancellationToken.None);
        await fixture.Catalog.ReloadAsync(null);
        var subscription = fixture.Catalog.Get("magpie-alpha")!;
        subscription.HasMainPage.Should().BeTrue();
        subscription.MainPageTitle.Should().Be("Demo alpha");
        subscription.MainPageVersion.Should().Be("1.0.0");
        fixture.Platforms.Get("alpha")!.DisplayName.Should().Be("Demo alpha");
        var alpha = fixture.Platforms.Get("alpha")!.Terminal;
        var beta = fixture.Platforms.Get("beta")!.Terminal;
        var models = await alpha.GetModelsAsync(new(), CancellationToken.None);
        var other = await beta.GetModelsAsync(new(), CancellationToken.None);
        models.Single().DisplayName.Should().Be(other.Single().DisplayName);
        models.Single().IsFree.Should().BeTrue();
        const string plugin = "magpie-alpha";
        var apiKey = Guid.NewGuid().ToString("N");
        await fixture.Catalog.MagpieLoginAsync(plugin, new("apiKey", "alpha", Key: apiKey), CancellationToken.None);
        var account = fixture.Linked.Single();
        account.Label.Should().Be("API Key ····" + apiKey[^4..]);
        MagpieAccounts.Summary((MagpieCredential)account.Credential).Values.Should().NotContain(apiKey);
        var usage = await fixture.Catalog.MagpieUsageAsync(plugin, "alpha", account.Id, CancellationToken.None);
        usage["plan"]!.GetValue<string>().Should().Be("Free plan");
        usage["windows"]!.AsArray().Single()!["display"]!.GetValue<string>().Should().Be("0.05 / 500");
        Func<Task> missingUsage = () => fixture.Catalog.MagpieUsageAsync(plugin, "alpha", "missing", CancellationToken.None);
        await missingUsage.Should().ThrowAsync<InvalidOperationException>();
        (await alpha.ValidateCredentialAsync(account.Credential, CancellationToken.None)).Success.Should().BeTrue();
        (await beta.ValidateCredentialAsync(account.Credential, CancellationToken.None)).Success.Should().BeFalse();
        var login = JsonSerializer.SerializeToElement(await fixture.Catalog.MagpieLoginAsync("magpie-beta",
            new("authorize", "beta", Method: 1), CancellationToken.None));
        await fixture.Catalog.MagpieLoginAsync("magpie-beta", new("callback", "beta", Method: 1,
            Generation: login.GetProperty("generation").GetString(), Session: login.GetProperty("session").GetString()), CancellationToken.None);
        (await beta.ValidateCredentialAsync(fixture.Linked.Single(a => a.Platform == "beta").Credential, CancellationToken.None))
            .Success.Should().BeTrue();
        await using var http = new PluginHttpClient(_ => Task.FromResult<PluginProxyBinding?>(null), new HttpClient());
        var request = new AdapterRequest { Model = "model", OriginalBody = JsonSerializer.SerializeToElement(new { model = "alias" }) };
        var context = new PluginAttemptContext
        {
            Account = account, PlatformName = "alpha", PluginKey = plugin, HttpClient = http,
            Request = request, CancellationToken = CancellationToken.None
        };
        var normal = await alpha.InvokeAsync(context);
        Encoding.UTF8.GetString(normal.Response.RawContent!).Should().Be("model");
        Func<Task> unknown = () => fixture.Catalog.SetMagpieOptionAsync(plugin, new("alpha", "unknown", true), CancellationToken.None);
        await unknown.Should().ThrowAsync<ArgumentException>();
        await fixture.Catalog.SetMagpieOptionAsync(plugin, new("alpha", "free", true), CancellationToken.None);
        var changed = await alpha.InvokeAsync(context);
        Encoding.UTF8.GetString(changed.Response.RawContent!).Should().Be("free");
        http.UsedDirect.Should().BeTrue();
        using var broken = MagpieZip("alpha", broken: true);
        Func<Task> update = () => fixture.Service.UploadAsync(broken, CancellationToken.None);
        await update.Should().ThrowAsync<InvalidOperationException>();
        fixture.Platforms.Get("alpha")!.Terminal.Should().BeSameAs(alpha);
        request.Stream = true;
        request.OriginalBody = JsonSerializer.SerializeToElement(new { model = "alias", stream = true });
        var stream = (await alpha.InvokeAsync(context)).Response;
        await using (stream.Lifetime!)
        {
            (await fixture.Catalog.SetEnabledAsync("magpie-beta", false))!.State.Should().Be("Disabled");
            fixture.Catalog.Get("magpie-beta")!.HasMainPage.Should().BeFalse();
            fixture.Platforms.Get("beta").Should().BeNull();
            var body = new StringBuilder();
            await foreach (var chunk in stream.RawStream!) body.Append(Encoding.UTF8.GetString(chunk.Span));
            body.ToString().Should().Be("data: [DONE]\n\n");
        }
        (await fixture.Catalog.SetEnabledAsync("magpie-beta", true))!.State.Should().Be("Active");
        fixture.Catalog.Get("magpie-beta")!.HasMainPage.Should().BeTrue();
        var settings = JsonSerializer.SerializeToElement(await fixture.Catalog.MagpieLoginAsync(plugin, new("methods"), CancellationToken.None));
        settings[0].GetProperty("options")[0].GetProperty("value").GetBoolean().Should().BeTrue();
        request.Stream = false;
        request.OriginalBody = JsonSerializer.SerializeToElement(new { model = "alias" });
        var restored = await fixture.Platforms.Get("alpha")!.Terminal.InvokeAsync(context);
        Encoding.UTF8.GetString(restored.Response.RawContent!).Should().Be("free");
        (await fixture.Catalog.RemovePackageAsync(plugin, CancellationToken.None)).Should().BeTrue();
        fixture.Platforms.Get("alpha").Should().BeNull();
    }

    [TestMethod]
    public async Task MagpiePlusStartsBackendAndExposesExternalDashboard()
    {
        if (MagpieBun.Status(null).ResolvedPath is null) Assert.Inconclusive("Install Bun to run the integration test.");
        await using var fixture = new Fixture();
        using var zip = Zip(new()
        {
            ["package.json"] = JsonSerializer.SerializeToUtf8Bytes(new
            {
                name = "magpie-workbuddy-plus", version = "0.8.62", main = "./index.mjs",
                keywords = new List<string> { "magpie", "opencode", "opencode-plugin", "workbuddy", "tools" },
                magpie = new { page = new { file = "page/index.html", title = "WorkBuddy Plus" }, compactInstalledRow = true }
            }),
            ["page/index.html"] = "<script src='bootstrap.js'></script>"u8.ToArray(),
            ["index.mjs"] = """
                export const WorkBuddyPlusPlugin = async () => ({
                  tool: {
                    status: {
                      description: 'WorkBuddy Plus status',
                      args: { type: 'object', properties: {} },
                      execute: async () => ({ backend: 'running', comSpec: process.env.ComSpec ?? '' })
                    }
                  }
                })
                """u8.ToArray()
        });
        var installed = await fixture.Service.UploadAsync(zip, CancellationToken.None);
        installed.Runtime.Should().Be("magpie");
        installed.State.Should().Be("Active");
        File.Exists(Path.Combine(fixture.Root, installed.PluginKey, "index.mjs")).Should().BeTrue();
        await fixture.Catalog.ReloadAsync(null);
        var page = fixture.Catalog.GetMagpiePage(installed.PluginKey)!;
        page.PageOnly.Should().BeTrue();
        page.RequiresBackend.Should().BeTrue();
        page.DefaultPort.Should().Be(3439);
        page.ExternalTitle.Should().Be("WorkBuddy Plus");
        page.Files.Should().BeEmpty();
        fixture.Platforms.All.Should().BeEmpty();
        fixture.Catalog.ActiveMagpieHost!.LoadedPackages[installed.PluginKey].Tools
            .Select(tool => tool!["name"]!.ToString()).Should().Contain("status");
        if (OperatingSystem.IsWindows())
        {
            var status = await fixture.Catalog.ActiveMagpieHost!.CallToolAsync(
                installed.PluginKey, "status", new(), 5000, null, CancellationToken.None);
            status!["text"]!.ToString().Should().ContainEquivalentOf("cmd.exe",
                "Plus 在 Windows 通过 ComSpec 拉起独立后台服务");
        }
    }

    [TestMethod]
    public async Task MagpieDisposalWaitsForBunToExit()
    {
        if (MagpieBun.Status(null).ResolvedPath is null) Assert.Inconclusive("Install Bun to run the integration test.");
        await using var fixture = new Fixture();
        using var zip = MagpieZip("shutdown");
        await fixture.Service.UploadAsync(zip, CancellationToken.None);
        var terminal = fixture.Platforms.Get("shutdown")!.Terminal;
        var models = await terminal.GetModelsAsync(new(), CancellationToken.None);
        using var bun = System.Diagnostics.Process.GetProcessById(int.Parse(models.Single().DisplayName, System.Globalization.CultureInfo.InvariantCulture));
        bun.HasExited.Should().BeFalse();
        await Task.WhenAll(fixture.Catalog.DisposeAsync().AsTask(), fixture.Catalog.DisposeAsync().AsTask());
        bun.HasExited.Should().BeTrue();
        Func<Task> reload = () => fixture.Catalog.ReloadAsync(null);
        await reload.Should().ThrowAsync<ObjectDisposedException>();
    }

    [TestMethod]
    public async Task MagpieGitHubBackendPluginRunsModuleAndPublishesPage()
    {
        if (MagpieBun.Status(null).ResolvedPath is null) Assert.Inconclusive("Install Bun to run the Magpie integration test.");
        await using var fixture = new Fixture();
        using var handler = new MagpieRegistry();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(c => c.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));
        using var service = new PluginReleaseService(factory.Object, fixture.Catalog);
        var token = CancellationToken.None;
        var spec = new MagpieSelection("github", "jichie/magpie-workbuddy-tasks");
        var preview = await service.ResolveMagpieAsync(spec, token);
        preview.Kind.Should().Be("provider");
        preview.Unsupported.Should().BeNull();
        preview.Name.Should().Be("WorkBuddy 任务");
        preview.PageOnly.Should().BeFalse();
        var installed = await service.InstallMagpieAsync(spec with { Version = preview.Version, Revision = preview.Revision }, token);
        installed.Runtime.Should().Be("magpie");
        installed.State.Should().Be("Active");
        installed.HasRealPage.Should().BeTrue();
        installed.HasDashboard.Should().BeTrue();
        installed.RequiresBackend.Should().BeTrue();
        installed.PageOnly.Should().BeFalse();
        var root = Path.Combine(fixture.Root, installed.PluginKey);
        File.Exists(Path.Combine(root, "page", "app.js")).Should().BeTrue();
        File.Exists(Path.Combine(root, "index.mjs")).Should().BeTrue();
        File.Exists(Path.Combine(root, "daemon.mjs")).Should().BeTrue();
        var host = fixture.Catalog.ActiveMagpieHost!;
        host.LoadedPackages[installed.PluginKey].Tools.Select(tool => tool!["name"]!.ToString())
            .Should().Contain("workbuddy_tasks_status");
        (await host.CallToolAsync(installed.PluginKey, "workbuddy_tasks_status", new(), 5000, null, token))!["text"]!
            .ToString().Should().Contain("\"backend\":\"running\"");
        await fixture.Catalog.ReloadAsync(null);
        var page = fixture.Catalog.GetMagpiePage(installed.PluginKey)!;
        page.Html.Should().Contain("Dashboard");
        page.PageOnly.Should().BeFalse();
        page.HasRealPage.Should().BeTrue();
        page.HasDashboard.Should().BeTrue();
        page.RequiresBackend.Should().BeTrue();
        page.DefaultPort.Should().Be(4390);
        page.Files.Should().ContainKey("app.js");
        fixture.Platforms.All.Should().BeEmpty();
        fixture.Linked.Should().BeEmpty();
    }

    [TestMethod]
    public async Task MagpieGitHubPreviewPinsCommitAndLoadsThirdPartyPage()
    {
        await using var fixture = new Fixture();
        var factory = new Mock<IHttpClientFactory>();
        using var handler = new MagpieRegistry();
        factory.Setup(c => c.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));
        using var service = new PluginReleaseService(factory.Object, fixture.Catalog);
        var token = CancellationToken.None;
        var spec = new MagpieSelection("github", "https://github.com/team/overview.git");
        var release = await service.ResolveMagpieAsync(spec, token);
        release.Package.Should().Be("@team/overview");
        Func<Task> stale = () => service.InstallMagpieAsync(spec with { Version = release.Version, Revision = "stale" }, token);
        await stale.Should().ThrowAsync<InvalidOperationException>();
        var installed = await service.InstallMagpieAsync(spec with { Version = release.Version, Revision = release.Revision }, token);
        fixture.Catalog.GetMagpiePage(installed.PluginKey)!.Html.Should().Contain("Overview");
        (await service.SourcesAsync(token)).Installations[installed.PluginKey].Spec.Should().Be("team/overview");
    }

    [TestMethod]
    public async Task MagpieSourcesPersistAndRequireConfirmationBeforeChangingOrigin()
    {
        await using var fixture = new Fixture();
        var factory = new Mock<IHttpClientFactory>();
        using var handler = new MagpieRegistry { Archive = MagpieTar("package/index.mjs"), BadHash = false };
        factory.Setup(c => c.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));
        using var service = new PluginReleaseService(factory.Object, fixture.Catalog);
        var token = CancellationToken.None;
        var source = await service.AddSourceAsync(new("测试市场", "https://example.org/registry.json"), token);
        using var reopened = new PluginReleaseService(factory.Object, fixture.Catalog);
        (await reopened.SourcesAsync(token)).Sources.Should().Contain(source);
        Func<Task> invalid = () => service.AddSourceAsync(new("invalid", "http://localhost/registry.json"), token);
        await invalid.Should().ThrowAsync<ArgumentException>();
        invalid = () => service.ResolveMagpieAsync(new("npm", "../bad"), token);
        await invalid.Should().ThrowAsync<ArgumentException>();
        var pkg = await service.ResolveMagpieAsync(new("npm", "@magpie-community/alpha@1.0.0"), token);
        pkg.Revision.Should().Be(handler.Integrity);
        if (MagpieBun.Status(null).ResolvedPath is not null)
        {
            var request = new MagpieSelection("npm", pkg.Package, pkg.Version, pkg.Revision);
            await service.InstallMagpieAsync(request, token);
            Func<Task> replace = () => service.InstallMagpieAsync(request with { Source = source.Id }, token);
            await replace.Should().ThrowAsync<InvalidOperationException>().WithMessage("*来源不同*");
            await service.InstallMagpieAsync(request with { Source = source.Id, Replace = true }, token);
            (await reopened.SourcesAsync(token)).Installations[pkg.Id].Source.Should().Be(source.Id);
        }
        await service.RemoveSourceAsync(source.Id, token);
        (await reopened.SourcesAsync(token)).Sources.Should().NotContain(source);
        invalid = () => service.MagpieMarketAsync(source.Id, token);
        await invalid.Should().ThrowAsync<ArgumentException>();
    }

    private static MemoryStream MagpieZip(string id, bool broken = false, bool single = false)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var manifest = zip.CreateEntry("package.json").Open())
                JsonSerializer.Serialize(manifest, new { name = "@magpie-community/" + id, version = "1.0.0", main = "./index.mjs" });
            using var module = new StreamWriter(zip.CreateEntry("index.mjs").Open());
            module.Write(broken ? "throw new Error('broken')" : $$"""
                export const Plugin = async ({ magpie }) => ({
                  config: async cfg => {
                    cfg.provider['{{id}}'] = { name: 'Demo {{id}}', api: 'https://test.invalid/v1',
                      npm: '@ai-sdk/openai-compatible', models: { model: {name: String(process.pid)} } }
                  },
                  provider: {
                    id: '{{id}}',
                    models: async provider => ({ ...provider.models, model: { ...provider.models.model, free: true } })
                  },
                  auth: { provider: '{{id}}', single: {{JsonSerializer.Serialize(single)}}, methods: [
                    {type:'api', label:'Key'},
                    {type:'oauth', label:'Test', authorize: async () => ({
                      method: 'code', callback: async code => ({type:'success', access:crypto.randomUUID(), refresh:crypto.randomUUID(),
                        ...JSON.parse(code || '{}') })
                    })},
                    {type:'api', label:'With identity', authorize: async inputs => ({type:'success', ...JSON.parse(inputs.identity)})},
                    {type:'oauth', label:'Auto', authorize: async () => ({
                      url: 'https://login.test/auto', instructions: '在浏览器中登录，完成后自动继续', method: 'auto', opened: true,
                      callback: async () => ({type:'success', access:crypto.randomUUID(), refresh:crypto.randomUUID(),
                        accountId: 'Auto User', uid: 'auto-1'})
                    })},
                    {type:'oauth', label:'Missing browser', authorize: async () => {
                      throw new Error('未检测到本机 Chrome 或 Edge')
                    } },
                    {type:'oauth', label:'Rejected callback', authorize: async () => ({
                      url: '', instructions: '', method: 'auto', opened: true,
                      callback: async () => ({type:'failed', error:'登录页拒绝了该账号'})
                    })}
                  ],
                    same: (a, b) => a.uid && b.uid ? a.uid === b.uid && a.enterpriseId === b.enterpriseId : undefined,
                    refresh: async () => ({ access: crypto.randomUUID(), expires: Date.now() + 3600000, renewed: true }),
                    usage: async () => ({ plan: 'Free plan', windows: [{
                      name: 'Credits', used: 0.01, display: '0.05 / 500', amount: 0.05, limit: 500, unit: 'credits',
                      resetsAt: '2099-01-01T00:00:00Z'
                    }] }),
                    options: [{ key: 'free', label: 'Free only' }],
                    loader: async getAuth => ({ fetch: async (url, init) => {
                      const data = JSON.parse(typeof init.body === 'string' ? init.body : new TextDecoder().decode(init.body))
                      const auth = await getAuth()
                      if (!url.endsWith('/v1/chat/completions')) throw new Error('bad request')
                      if (auth.type === 'oauth') return new Response(auth.enterpriseId)
                      if (!auth.key) throw new Error('missing key')
                      if (data.stream) return new Response('data: [DONE]\n\n', {headers:{'content-type':'text/event-stream'} })
                      return new Response(magpie.option('{{id}}', 'free') ? 'free' : data.model)
                    } })
                  }
                })
                """);
        }
        stream.Position = 0;
        return stream;
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("different-zip-folder/")]
    public async Task UploadsBothJsLayoutsAndReplacesOnlyTheSamePlugin(string prefix)
    {
        await using var fixture = new Fixture();
        using var first = JsZip("upload-js", "1.0", prefix, extra: true);
        var descriptor = await fixture.Service.UploadAsync(first, CancellationToken.None);
        descriptor.PluginKey.Should().Be("upload-js");
        descriptor.State.Should().Be("Active");
        descriptor.Runtime.Should().Be("jint");
        using var other = JsZip("other-js", "1.0", "");
        await fixture.Service.UploadAsync(other, CancellationToken.None);
        var otherSnapshot = fixture.Catalog.Get("other-js")!.DirectoryPath;
        var snapshot = descriptor.DirectoryPath;
        using var second = JsZip("upload-js", "2.0", prefix);
        var replacement = await fixture.Service.UploadAsync(second, CancellationToken.None);
        replacement.Version.Should().Be("2.0");
        replacement.DirectoryPath.Should().NotBe(snapshot);
        fixture.Catalog.Get("other-js")!.DirectoryPath.Should().Be(otherSnapshot);
        File.Exists(Path.Combine(fixture.Root, "upload-js", "obsolete.txt")).Should().BeFalse();
        Directory.EnumerateDirectories(Path.Combine(fixture.Root, ".subscription", ".uploads")).Should().BeEmpty();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InvalidReplacementRestoresFilesAndStateThenValidUploadActivates(bool disabled)
    {
        await using var fixture = new Fixture();
        using var first = JsZip("upload-js", "1.0", "");
        await fixture.Service.UploadAsync(first, CancellationToken.None);
        if (disabled) await fixture.Catalog.SetEnabledAsync("upload-js", false, CancellationToken.None);
        var snapshot = fixture.Catalog.Get("upload-js")!.DirectoryPath;
        using var broken = JsZip("upload-js", "2.0", "", broken: true);
        Func<Task> upload = () => fixture.Service.UploadAsync(broken, CancellationToken.None);
        await upload.Should().ThrowAsync<InvalidOperationException>();
        fixture.Catalog.Get("upload-js")!.State.Should().Be(disabled ? "Disabled" : "Active");
        fixture.Catalog.Get("upload-js")!.DirectoryPath.Should().Be(snapshot);
        (await File.ReadAllTextAsync(Path.Combine(fixture.Root, "upload-js", "plugin.json"))).Should().Contain("1.0");
        using var valid = JsZip("upload-js", "3.0", "");
        (await fixture.Service.UploadAsync(valid, CancellationToken.None)).State.Should().Be("Active");
        File.Exists(Path.Combine(fixture.Root, ".disabled", "upload-js.disabled")).Should().BeFalse();
    }

    [TestMethod]
    public async Task ManualReloadReportsEachAttemptWithoutExposingPluginExceptions()
    {
        await using var fixture = new Fixture();
        foreach (var id in new[] { "healthy", "broken", "standby" })
        {
            using var archive = JsZip(id, "1.0", "");
            await fixture.Service.UploadAsync(archive, CancellationToken.None);
        }
        await fixture.Catalog.SetEnabledAsync("standby", false);
        await using var app = await StartReloadServer(fixture.Catalog, fixture.Root);
        using var client = app.GetTestClient();
        using var legacyBatch = await client.PostAsync("/api/admin/plugins/reload", null);
        legacyBatch.EnsureSuccessStatusCode();
        (await legacyBatch.Content.ReadFromJsonAsync<PluginDescriptor[]>())!.Should().HaveCount(3);
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "broken", "server", "plugin.mjs"),
            "throw new Error('private exception detail'); export function invoke() {}");
        using var response = await client.PostAsync("/api/admin/plugins/reload?details=true", null);
        response.EnsureSuccessStatusCode();
        var results = (await response.Content.ReadFromJsonAsync<PluginReloadResult[]>())!;
        results.Should().Contain(new PluginReloadResult("healthy", "loaded", "1.0", null));
        results.Should().Contain(new PluginReloadResult("standby", "disabled", null, null));
        var failure = results.Single(item => item.PluginKey == "broken");
        failure.Outcome.Should().Be("failed");
        failure.ActiveVersion.Should().Be("1.0");
        failure.Reason.Should().NotBeNullOrWhiteSpace().And.NotContain("private exception detail");
        using var singleDetail = await client.PostAsync("/api/admin/plugins/broken/reload?details=true", null);
        singleDetail.EnsureSuccessStatusCode();
        (await singleDetail.Content.ReadFromJsonAsync<PluginReloadResult[]>())!.Should().ContainSingle().Which.Should().Be(failure);
        using var legacy = await client.PostAsync("/api/admin/plugins/broken/reload", null);
        legacy.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var success = await client.PostAsync("/api/admin/plugins/healthy/reload", null);
        success.EnsureSuccessStatusCode();
        (await success.Content.ReadFromJsonAsync<PluginDescriptor>())!.PluginKey.Should().Be("healthy");
        using var absent = await client.PostAsync("/api/admin/plugins/missing/reload?details=true", null);
        absent.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task LegacyCatalogSupportsBodylessReloadButDoesNotInventDetailedResults()
    {
        await using var fixture = new Fixture();
        Directory.CreateDirectory(fixture.Root);
        var catalog = new Mock<IPluginCatalog>();
        catalog.SetupGet(service => service.All).Returns([]);
        await using var app = await StartReloadServer(catalog.Object, fixture.Root);
        using var client = app.GetTestClient();
        using var legacy = await client.PostAsync("/api/admin/plugins/reload", null);
        legacy.EnsureSuccessStatusCode();
        using var detail = await client.PostAsync("/api/admin/plugins/one/reload?details=true", null);
        detail.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
        catalog.Verify(service => service.ReloadAsync(null, It.IsAny<CancellationToken>()), Times.Once);
        catalog.Verify(service => service.ReloadAsync("one", It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<WebApplication> StartReloadServer(IPluginCatalog catalog, string root)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root, EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IPluginCatalog>(catalog);
        var app = builder.Build();
        ApiEndpoints.MapPluginReloadEndpoints(app);
        await app.StartAsync();
        return app;
    }

    [TestMethod]
    [DataRow("wrong-id", "jint", "2.0", "1", false)]
    [DataRow("upload-js", "dotnet", "2.0", "1", false)]
    [DataRow("upload-js", "jint", "1.9", "1", false)]
    [DataRow("upload-js", "jint", "2.0", "9", false)]
    [DataRow("upload-js", "jint", "2.0", "1", true)]
    public async Task SubscriptionPreflightRejectsInvalidReplacementWhilePluginIsDisabled(
        string actualId, string indexedRuntime, string actualVersion, string hostApi, bool broken)
    {
        await using var fixture = new Fixture();
        using var first = JsZip("upload-js", "1.0", "");
        await fixture.Service.UploadAsync(first, CancellationToken.None);
        await fixture.Catalog.SetEnabledAsync("upload-js", false);
        using var candidate = JsZip(actualId, actualVersion, "", broken: broken, hostApi: hostApi);
        var staging = Path.Combine(fixture.Root, ".candidate");
        ZipFile.ExtractToDirectory(candidate, staging);
        var entry = new PluginReleaseEntry("upload-js", "test", "test", indexedRuntime, "2.0", "upload-js.zip", "", 0);
        Func<Task> install = () => fixture.Service.InstallPreparedPackageAsync(staging, entry, CancellationToken.None);
        if (broken || hostApi != "1") await install.Should().ThrowAsync<InvalidOperationException>();
        else await install.Should().ThrowAsync<InvalidDataException>().WithMessage("*release index*");
        fixture.Catalog.Get("upload-js")!.State.Should().Be("Disabled");
        fixture.Catalog.Get("upload-js")!.Version.Should().Be("1.0");
        (await File.ReadAllTextAsync(Path.Combine(fixture.Root, "upload-js", "plugin.json"))).Should().Contain("\"version\":\"1.0\"");
    }

    [TestMethod]
    public async Task DisabledUpdatePreparesJavaScriptWithoutRunningModuleOrHooks()
    {
        await using var fixture = new Fixture();
        using var first = JsZip("upload-js", "1.0", "");
        await fixture.Service.UploadAsync(first, CancellationToken.None);
        await fixture.Catalog.SetEnabledAsync("upload-js", false);
        using var candidate = JsZip("upload-js", "2.0", "");
        var staging = Path.Combine(fixture.Root, ".candidate");
        ZipFile.ExtractToDirectory(candidate, staging);
        await File.WriteAllTextAsync(Path.Combine(staging, "server", "plugin.mjs"), "throw new Error('must not run'); export function invoke() {}");
        var release = new PluginReleaseEntry("upload-js", "test", "test", "jint", "2.0", "upload-js.zip", "", 0);
        await fixture.Service.InstallPreparedPackageAsync(staging, release, CancellationToken.None);
        fixture.Catalog.Get("upload-js")!.State.Should().Be("Disabled");
        fixture.Catalog.Get("upload-js")!.Version.Should().Be("2.0");
    }

    [TestMethod]
    public async Task CSharpPackageChecksDeclaredContractsFromMetadataBeforeInstallation()
    {
        await using var fixture = new Fixture();
        var staging = Directory.CreateDirectory(Path.Combine(fixture.Root, ".candidate")).FullName;
        var assembly = new PersistedAssemblyBuilder(new AssemblyName("Example") { Version = new Version(1, 0) }, typeof(object).Assembly);
        var contract = typeof(PluginContractAttribute);
        assembly.SetCustomAttribute(new CustomAttributeBuilder(contract.GetConstructor(Type.EmptyTypes)!, [],
            [contract.GetProperty("MinVersion")!, contract.GetProperty("MaxVersion")!], ["9.0", "9.1"]));
        var terminal = assembly.DefineDynamicModule("Example").DefineType("TestTerminal", TypeAttributes.Public);
        terminal.SetCustomAttribute(new CustomAttributeBuilder(typeof(PlatformAdapterAttribute).GetConstructor([typeof(string)])!, ["sample"]));
        terminal.CreateType();
        assembly.Save(Path.Combine(staging, "example.dll"));
        var entry = new PluginReleaseEntry("sample", "Example", "test", "dotnet", "1.0", "sample.zip", "", 0);
        Func<Task> install = () => fixture.Service.InstallPreparedPackageAsync(staging, entry, CancellationToken.None);
        await install.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Contracts 2.0*");
        Directory.Exists(Path.Combine(fixture.Root, "sample")).Should().BeFalse();
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("not-the-plugin-id/")]
    public async Task UploadsCSharpWithoutManifestOrDepsAndWithPrivateDlls(string prefix)
    {
        await using var fixture = new Fixture();
        var dll = await File.ReadAllBytesAsync(typeof(UploadFixtureTerminal).Assembly.Location);
        var files = new Dictionary<string, byte[]>
        {
            [prefix + "Plugins.UploadFixture.dll"] = dll,
            [prefix + "native-dependency.dll"] = [0, 1, 2]
        };
        if (prefix.Length > 0)
            files[prefix + "plugin.json"] = Encoding.UTF8.GetBytes("""{"id":"upload-fixture","runtime":"dotnet","description":"with manifest"}""");
        using var zip = Zip(files);
        var result = await fixture.Service.UploadAsync(zip, CancellationToken.None);
        result.PluginKey.Should().Be("upload-fixture");
        result.State.Should().Be("Active");
        result.Runtime.Should().Be("dotnet");
        var manifest = await File.ReadAllTextAsync(Path.Combine(fixture.Root, "upload-fixture", "plugin.json"));
        manifest.Should().Contain("\"assembly\":\"Plugins.UploadFixture.dll\"");
        // 同包重传必须替换并重载，而不是保留旧运行时。
        zip.Position = 0;
        var replaced = await fixture.Service.UploadAsync(zip, CancellationToken.None);
        replaced.DirectoryPath.Should().NotBe(result.DirectoryPath);
    }

    [TestMethod]
    [DataRow("../outside.txt")]
    [DataRow("/absolute.txt")]
    [DataRow("folder/../../outside.txt")]
    [DataRow("C:/outside.txt")]
    [DataRow("folder\\file.txt")]
    [DataRow("file.txt:stream")]
    [DataRow("folder./file.txt")]
    [DataRow("CON.txt")]
    [DataRow("PLUGIN.JSON")]
    public async Task RejectsUnsafeAndCaseCollidingPaths(string path)
    {
        await using var fixture = new Fixture();
        using var zip = Zip(new Dictionary<string, byte[]>
        {
            ["plugin.json"] = Encoding.UTF8.GetBytes("{}"),
            [path] = [1]
        });
        Func<Task> upload = () => fixture.Service.UploadAsync(zip, CancellationToken.None);
        await upload.Should().ThrowAsync<InvalidDataException>();
        fixture.Catalog.All.Should().BeEmpty();
        File.Exists(Path.Combine(fixture.Root, "outside.txt")).Should().BeFalse();
    }

    [TestMethod]
    public async Task RejectsLinksTooManyEntriesAndMultiplePackages()
    {
        await using var fixture = new Fixture();
        using var linked = new MemoryStream();
        using (var zip = new ZipArchive(linked, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("plugin.json");
            entry.ExternalAttributes = 0xA000 << 16;
        }
        linked.Position = 0;
        Func<Task> upload = () => fixture.Service.UploadAsync(linked, CancellationToken.None);
        await upload.Should().ThrowAsync<InvalidDataException>();
        using var many = Zip(Enumerable.Range(0, 2001).ToDictionary(i => i == 0 ? "plugin.json" : i + ".txt", _ => Array.Empty<byte>()));
        upload = () => fixture.Service.UploadAsync(many, CancellationToken.None);
        await upload.Should().ThrowAsync<InvalidDataException>();
        using var multiple = Zip(new Dictionary<string, byte[]> { ["a/plugin.json"] = [1], ["b/plugin.json"] = [1] });
        upload = () => fixture.Service.UploadAsync(multiple, CancellationToken.None);
        await upload.Should().ThrowAsync<InvalidDataException>();
    }

    [TestMethod]
    public async Task RejectsOversizedExtractedEntryBeforeWritingItsBody()
    {
        await using var fixture = new Fixture();
        using var archive = Zip(new Dictionary<string, byte[]> { ["plugin.json"] = [1] });
        var bytes = archive.ToArray();
        // 伪造中央目录中的解压长度，无需实际分配或写出 300 MiB。
        var central = bytes.AsSpan().IndexOf(new byte[] { 0x50, 0x4b, 0x01, 0x02 });
        central.Should().BeGreaterThan(0);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + 24), 300 * 1024 * 1024 + 1);
        using var oversized = new MemoryStream(bytes);
        Func<Task> upload = () => fixture.Service.UploadAsync(oversized, CancellationToken.None);
        await upload.Should().ThrowAsync<InvalidDataException>();
        fixture.Catalog.All.Should().BeEmpty();
    }

    [TestMethod]
    public async Task ReleaseArchiveExtractionStillRequiresItsDeclaredTopLevelDirectory()
    {
        await using var fixture = new Fixture();
        using var bytes = JsZip("upload-js", "1.0", "upload-js/");
        using var zip = new ZipArchive(bytes);
        await PluginReleaseService.ExtractPackageAsync(zip, Path.Combine(fixture.Root, "extracted"), "upload-js/", CancellationToken.None);
        File.Exists(Path.Combine(fixture.Root, "extracted", "plugin.json")).Should().BeTrue();
        using var flat = JsZip("upload-js", "1.0", "");
        using var wrong = new ZipArchive(flat);
        Func<Task> extract = () => PluginReleaseService.ExtractPackageAsync(wrong,
            Path.Combine(fixture.Root, "invalid"), "upload-js/", CancellationToken.None);
        await extract.Should().ThrowAsync<InvalidDataException>();
    }

    [TestMethod]
    public async Task UploadEndpointAcceptsMultipartAndValidatesFileCountAndSize()
    {
        await using var fixture = new Fixture();
        using var zip = JsZip("upload-js", "1.0", "");
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new ByteArrayContent(zip.ToArray()), "file", "arbitrary-name.zip");
        var context = new DefaultHttpContext();
        context.Request.ContentType = multipart.Headers.ContentType!.ToString();
        context.Request.Body = new MemoryStream(await multipart.ReadAsByteArrayAsync());
        context.Request.ContentLength = context.Request.Body.Length;
        var result = await PluginReleaseEndpoints.UploadAsync(context.Request, fixture.Service, CancellationToken.None);
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(200);
        context.Request.ContentLength = PluginReleaseService.MaxArchiveBytes + 2 * 1024 * 1024;
        result = await PluginReleaseEndpoints.UploadAsync(context.Request, fixture.Service, CancellationToken.None);
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(413);
        context.Request.ContentLength = null;
        context.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>());
        result = await PluginReleaseEndpoints.UploadAsync(context.Request, fixture.Service, CancellationToken.None);
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(400);
    }

    [TestMethod]
    public async Task UploadEndpointIsProtectedByAdminSessionAndCsrf()
    {
        var options = new Mock<IOptionsMonitor<AuthOptions>>();
        options.SetupGet(value => value.CurrentValue).Returns(new AuthOptions
        {
            Admin = new AdminOptions { Users = [new AdminUserOptions { Username = "admin", Password = "test-password" }] }
        });
        var auth = new AdminAuthService(options.Object, new PasswordHasher(), NullLogger<AdminAuthService>.Instance);
        var session = auth.Login("admin", "test-password").SessionId!;
        var called = false;
        var middleware = new AdminSessionMiddleware(_ => { called = true; return Task.CompletedTask; }, auth, options.Object);
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        foreach (var expected in new[] { 401, 403, 200 })
        {
            called = false;
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Path = "/api/admin/plugins/upload";
            context.Request.Method = "POST";
            context.Response.Body = new MemoryStream();
            if (expected != 401) context.Request.Headers.Cookie = $"router_admin_session={session}; router_admin_csrf=token";
            if (expected == 200) context.Request.Headers["X-CSRF-Token"] = "token";
            await middleware.InvokeAsync(context);
            context.Response.StatusCode.Should().Be(expected);
            called.Should().Be(expected == 200);
        }
    }

    [TestMethod]
    public async Task RejectsSpoofedManifestIdAndMultipleCSharpPlugins()
    {
        await using var fixture = new Fixture();
        var dll = await File.ReadAllBytesAsync(typeof(UploadFixtureTerminal).Assembly.Location);
        using var wrongId = Zip(new Dictionary<string, byte[]>
        {
            ["plugin.json"] = Encoding.UTF8.GetBytes("""{"id":"other","runtime":"dotnet"}"""),
            ["fixture.dll"] = dll
        });
        Func<Task> upload = () => fixture.Service.UploadAsync(wrongId, CancellationToken.None);
        await upload.Should().ThrowAsync<InvalidDataException>();
        using var multiple = Zip(new Dictionary<string, byte[]> { ["one.dll"] = dll, ["two.dll"] = dll });
        upload = () => fixture.Service.UploadAsync(multiple, CancellationToken.None);
        await upload.Should().ThrowAsync<InvalidDataException>();
        fixture.Catalog.All.Should().BeEmpty();
    }

    [TestMethod]
    public async Task RejectsNestedAndMixedRuntimePackages()
    {
        await using var fixture = new Fixture();
        foreach (var nested in new[] { true, false })
        {
            using var zip = JsZip("upload-js", "1.0", "");
            using (var update = new ZipArchive(zip, ZipArchiveMode.Update, leaveOpen: true))
            {
                using var output = update.CreateEntry(nested ? "other/plugin.json" : "fixture.dll").Open();
                output.Write(nested ? Encoding.UTF8.GetBytes("{}")
                    : await File.ReadAllBytesAsync(typeof(UploadFixtureTerminal).Assembly.Location));
            }
            zip.Position = 0;
            Func<Task> upload = () => fixture.Service.UploadAsync(zip, CancellationToken.None);
            await upload.Should().ThrowAsync<InvalidDataException>();
        }
        fixture.Catalog.All.Should().BeEmpty();
    }

    [TestMethod]
    public async Task LocalReplacementClearsOnlyItsReleaseAssociation()
    {
        await using var fixture = new Fixture();
        var subscriptionRoot = Path.Combine(fixture.Root, ".subscription");
        Directory.CreateDirectory(subscriptionRoot);
        var state = Path.Combine(subscriptionRoot, "subscriptions.json");
        await File.WriteAllTextAsync(state, """
            {"repositories":[{"owner":"test","repo":"repo"}],
             "installations":[{"pluginId":"upload-js","owner":"test","repo":"repo","tag":"v1","sha256":"old","description":"old"},
                              {"pluginId":"other","owner":"test","repo":"repo","tag":"v1","sha256":"old","description":"other"}]}
            """);
        using var zip = JsZip("upload-js", "1.0", "");
        await fixture.Service.UploadAsync(zip, CancellationToken.None);
        (await fixture.Service.InstallationsAsync(CancellationToken.None)).Single().PluginId.Should().Be("other");
        (await fixture.Service.RepositoriesAsync(CancellationToken.None)).Should().ContainSingle();
    }

    private static MemoryStream JsZip(string id, string version, string prefix, bool extra = false, bool broken = false, string hostApi = "1")
    {
        var manifest = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, id, name = id, version, runtime = "jint", hostApi, format = "esm-bundle",
            entry = "server/plugin.mjs", platform = new { name = id }, hooks = new { invoke = "invoke" }
        });
        var files = new Dictionary<string, byte[]>
        {
            [prefix + "plugin.json"] = Encoding.UTF8.GetBytes(manifest),
            [prefix + "server/plugin.mjs"] = Encoding.UTF8.GetBytes(broken ? "broken {" :
                "export function invoke(ctx) { return { response: { kind: 'error', statusCode: 400, message: 'fixture' } }; }")
        };
        if (extra) files[prefix + "obsolete.txt"] = [1];
        return Zip(files);
    }

    private static MemoryStream Zip(Dictionary<string, byte[]> files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, bytes) in files)
            {
                using var output = zip.CreateEntry(name).Open();
                output.Write(bytes);
            }
        stream.Position = 0;
        return stream;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(AppContext.BaseDirectory, "test-data", "upload-" + Guid.NewGuid().ToString("N"));
        public PluginCatalog Catalog { get; }
        public PluginReleaseService Service { get; }
        public PlatformRegistry Platforms { get; } = new();
        public List<Account> Linked { get; } = [];
        public List<TaskLog> TaskLogs { get; } = [];

        public Fixture(IAccountService? accounts = null, IConfiguration? configuration = null)
        {
            var taskLogs = new Mock<ITaskLogStore>();
            taskLogs.Setup(store => store.WriteAsync(It.IsAny<TaskLog>(), It.IsAny<CancellationToken>()))
                .Callback((TaskLog log, CancellationToken _) => TaskLogs.Add(log))
                .Returns(Task.CompletedTask);
            var hosts = new Mock<IPluginHostFactory>();
            hosts.Setup(host => host.Create(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
                .Returns((string key, IReadOnlyList<string> _) =>
                {
                    var host = PluginTestHost.Create(key);
                    Mock.Get(host.Services.Accounts).Setup(a => a.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                        .ReturnsAsync((string id, CancellationToken _) => Linked.SingleOrDefault(a => a.PluginKey == key && a.Id == id));
                    Mock.Get(host.Services.Accounts).Setup(a => a.ListAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                        .ReturnsAsync((string? platform, CancellationToken _) => Linked.Where(a => a.PluginKey == key && a.Platform == platform).ToArray());
                    Mock.Get(host.Services.Accounts).Setup(a => a.PatchAsync(It.IsAny<Account>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
                        .ReturnsAsync((Account a, IReadOnlyList<string> fields, CancellationToken _) =>
                        {
                            if (fields.Contains("credential")) a.CredentialVersion++;
                            return a;
                        });
                    Mock.Get(host.Services.Accounts).Setup(a => a.SaveAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                        .Returns((Account a, CancellationToken _) => { a.CredentialVersion = 1; Linked.Add(a); return Task.FromResult(a); });
                    return host;
                });
            Catalog = new PluginCatalog(Platforms, Mock.Of<IModelCatalog>(), hosts.Object,
                new PluginPolicyRegistry(), null!, null!, Mock.Of<IPluginLogSink>(), NullLogger<PluginCatalog>.Instance,
                Options.Create(new PluginExecutionOptions()),
                new PluginModelCooldownStore(Mock.Of<ISharedKeyValueStore>(), NullLogger<PluginModelCooldownStore>.Instance),
                configuration, accounts, taskLogs.Object);
            typeof(PluginCatalog).GetField("_pluginRoot", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Catalog, Root);
            Service = new PluginReleaseService(Mock.Of<IHttpClientFactory>(), Catalog);
        }

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            await Catalog.DisposeAsync();
            // 只清理本测试创建的独立目录；DLL 快照可能被 CLR 延迟释放。
            try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
