using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Router.Contracts.Domain;
using Router.Host.Api;
using Router.Host.Configuration;
using Router.Host.Plugins.Magpie;
using Router.Host.Privacy;
using Router.Host.Security;

namespace Router.Tests;

[TestClass]
public sealed class MagpieGatewayTests
{
    [TestMethod]
    [DoNotParallelize]
    public void HostEnvironmentIsolatesPluginDataAndGateway()
    {
        var data = Path.Combine("test", "magpie");
        var values = new Dictionary<string, string?>
        {
            ["XDG_CONFIG_HOME"] = "/app/data/magpie-home/.config",
            ["XDG_DATA_HOME"] = "/app/data/magpie-home/.local/share",
            ["SSL_CERT_FILE"] = "/etc/ssl/private-ca.pem",
            ["MAGPIE_HTTPS_PROXY"] = "http://magpie-proxy:8080",
            ["HTTPS_PROXY"] = "http://host-proxy:8080",
            ["HTTP_PROXY"] = "http://host-http-proxy:8080",
            ["ALL_PROXY"] = "socks5://host-all-proxy:1080",
            ["NO_PROXY"] = "localhost,.internal",
            ["PROGRAMFILES"] = @"C:\Program Files",
            ["PROGRAMFILES(X86)"] = @"C:\Program Files (x86)",
            ["PROGRAMW6432"] = @"C:\Program Files",
            ["WINDIR"] = @"C:\Windows",
            ["PATHEXT"] = ".COM;.EXE;.BAT",
            ["DISPLAY"] = ":99",
            ["WAYLAND_DISPLAY"] = "wayland-0",
            ["XAUTHORITY"] = "/run/user/1000/xauthority",
            ["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=/run/user/1000/bus",
            ["XDG_RUNTIME_DIR"] = "/run/user/1000",
            ["XINGCHI_BROWSER"] = "/opt/browser/chrome",
            ["XINGCHI_PROFILE"] = "/app/data/xingchi-profile",
            ["ROUTER2API_Database__Path"] = "/private/router.db",
            ["WORKBUDDY_PLUS_DIR"] = "/single-plugin",
            ["WORKBUDDY_PLUS_MAGPIE_DIR"] = "/single-plugin/magpie"
        };
        var previous = values.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (key, value) in values) Environment.SetEnvironmentVariable(key, value);
            var env = MagpieHost.BuildEnvironment(data, "127.0.0.1:45678");
            env["MAGPIE_CONFIG_DIR"].Should().Be(data);
            env["WB_CONFIG_DIR"].Should().Be(data);
            env["MAGPIE_FINGERPRINT_DATA_DIR"].Should().Be(Path.Combine(data, "fingerprint"));
            env["MAGPIE_ADDR"].Should().Be("127.0.0.1:45678");
            env["MAGPIE_FINGERPRINT_GATEWAY"].Should().Be("http://127.0.0.1:45678");
            env["XDG_CONFIG_HOME"].Should().Be("/app/data/magpie-home/.config");
            env["XDG_DATA_HOME"].Should().Be("/app/data/magpie-home/.local/share");
            env["SSL_CERT_FILE"].Should().Be("/etc/ssl/private-ca.pem");
            env["MAGPIE_HTTPS_PROXY"].Should().Be("http://magpie-proxy:8080");
            env["MAGPIE_HTTP_PROXY"].Should().Be("http://host-http-proxy:8080");
            env["MAGPIE_ALL_PROXY"].Should().Be("socks5://host-all-proxy:1080");
            env["MAGPIE_NO_PROXY"].Should().Be("localhost,.internal");
            env["PROGRAMFILES"].Should().Be(@"C:\Program Files");
            env["PROGRAMFILES(X86)"].Should().Be(@"C:\Program Files (x86)");
            env["PROGRAMW6432"].Should().Be(@"C:\Program Files");
            env["WINDIR"].Should().Be(@"C:\Windows");
            env["PATHEXT"].Should().Be(".COM;.EXE;.BAT");
            env["DISPLAY"].Should().Be(":99");
            env["WAYLAND_DISPLAY"].Should().Be("wayland-0");
            env["XAUTHORITY"].Should().Be("/run/user/1000/xauthority");
            env["DBUS_SESSION_BUS_ADDRESS"].Should().Be("unix:path=/run/user/1000/bus");
            env["XDG_RUNTIME_DIR"].Should().Be("/run/user/1000");
            env["XINGCHI_BROWSER"].Should().Be("/opt/browser/chrome");
            env["XINGCHI_PROFILE"].Should().Be("/app/data/xingchi-profile");
            env.Should().NotContainKeys(
                "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY", "ROUTER2API_Database__Path",
                "WORKBUDDY_PLUS_DIR", "WORKBUDDY_PLUS_MAGPIE_DIR");
            if (!OperatingSystem.IsWindows()) env["PWD"].Should().Be(Path.GetFullPath(data));

            var noAddress = MagpieHost.BuildEnvironment(data, null);
            noAddress.Should().NotContainKey("MAGPIE_ADDR");
            noAddress.Should().NotContainKey("MAGPIE_FINGERPRINT_GATEWAY");
        }
        finally
        {
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
        }
    }

    [TestMethod]
    public void GatewayModelsExposeSupportedEndpointsAndSkipUnsupportedModels()
    {
        var rows = MagpieGatewayModels.Rows([
            new ModelDescriptor("workbuddy/claude-sonnet", "Claude Sonnet", ContextWindow: 200000,
                SupportsReasoning: true, ReasoningLevels: ["low", "high"])
            {
                PreferredEndpoint = "/v1/messages",
                IsFree = true
            },
            new ModelDescriptor("zen/free-model", "Free Model") { IsFree = true },
            new ModelDescriptor("voice/tts", "TTS") { PreferredEndpoint = "/v1/audio/speech" },
            new ModelDescriptor("embed/model", "Embed") { PreferredEndpoint = "/v1/embeddings" },
            new ModelDescriptor("plain-alias", "Alias")
        ]);

        rows.Should().HaveCount(2);
        var first = rows[0]!.AsObject();
        first["id"]!.GetValue<string>().Should().Be("workbuddy/claude-sonnet");
        first["object"]!.GetValue<string>().Should().Be("model");
        first["owned_by"]!.GetValue<string>().Should().Be("workbuddy");
        first["magpie_by"]!.GetValue<string>().Should().Be("workbuddy");
        first["name"]!.GetValue<string>().Should().Be("Claude Sonnet");
        first["display_name"]!.GetValue<string>().Should().Be("Claude Sonnet");
        Strings(first["native_endpoints"]).Should().Equal("/v1/messages");
        Strings(first["reasoning_levels"]).Should().Equal("low", "high");
        first["service_tiers"]!.AsArray().Should().BeEmpty();
        first["context_window"]!.GetValue<int>().Should().Be(200000);
        first["supports_reasoning"]!.GetValue<bool>().Should().BeTrue();
        first["free"]!.GetValue<bool>().Should().BeTrue();

        var second = rows[1]!.AsObject();
        Strings(second["native_endpoints"]).Should().Equal("/v1/messages", "/v1/responses", "/v1/chat/completions");
        second["free"]!.GetValue<bool>().Should().BeTrue();
    }

    [TestMethod]
    public void GatewayAccountsProjectIdentityWithoutSecretsAndMatchAllAliases()
    {
        var oauth = MakeAccount("workbuddy", "acc-1",
            """{"type":"oauth","accountId":"alice@example.com","uid":"uid-1","access":"{{SECRET_9f2k3m4n}}","refresh":"{{SECRET_7p8q9r0s}}"}""",
            label: "Alice");
        var api = MakeAccount("zen", "acc-2", """{"type":"api","key":"{{SECRET_3t4u5v6w}}"}""", label: "API Key ····cdef");
        var cooling = MakeAccount("workbuddy", "acc-3",
            """{"type":"oauth","accountId":"bob@example.com"}""", ResourceState.Cooling);
        var disabled = MakeAccount("workbuddy", "acc-4",
            """{"type":"oauth","accountId":"carol@example.com"}""", ResourceState.Disabled);
        var foreign = new Account { Id = "plain", Platform = "workbuddy", Credential = new ApiKeyCredential("sk-plain") };

        MagpieGatewayAccounts.Describe(foreign).Should().BeNull();
        var identity = MagpieGatewayAccounts.Describe(oauth)!;
        identity.Provider.Should().Be("workbuddy");
        identity.User.Should().Be("alice@example.com");
        identity.Alias.Should().Be("Alice");
        identity.AccountId.Should().Be("alice@example.com");
        identity.Uid.Should().Be("uid-1");
        identity.On.Should().BeTrue();
        identity.Kind.Should().Be("account");
        JsonSerializer.Serialize(identity).Should().NotContain("SECRET").And.NotContain("access").And.NotContain("refresh");
        MagpieGatewayAccounts.Describe(api)!.Kind.Should().Be("key");
        MagpieGatewayAccounts.Describe(cooling)!.On.Should().BeTrue();
        MagpieGatewayAccounts.Describe(disabled)!.On.Should().BeFalse();

        Account[] accounts = [oauth, api, cooling, disabled];
        MagpieGatewayAccounts.Match(accounts, "alice@example.com", null).Should().BeSameAs(oauth);
        MagpieGatewayAccounts.Match(accounts, "ALICE@EXAMPLE.COM", null).Should().BeSameAs(oauth);
        MagpieGatewayAccounts.Match(accounts, "acc-1", null).Should().BeSameAs(oauth);
        MagpieGatewayAccounts.Match(accounts, "uid-1", null).Should().BeSameAs(oauth);
        MagpieGatewayAccounts.Match(accounts, "Alice", null).Should().BeSameAs(oauth);
        MagpieGatewayAccounts.Match(accounts, "nobody@example.com", null).Should().BeNull();
        MagpieGatewayAccounts.Match(accounts, "alice@example.com",
            new HashSet<string>(["zen"], StringComparer.OrdinalIgnoreCase)).Should().BeNull();

        MagpieGatewayAccounts.DecodeHeader("%61lice%40example.com").Should().Be("alice@example.com");
        MagpieGatewayAccounts.DecodeHeader(" ").Should().BeNull();
        MagpieGatewayAccounts.DecodeHeader(new string('a', 2000)).Should().BeEmpty();
    }

    [TestMethod]
    public void RouteTrackerExpiresEntriesAndSerializesFingerprintShape()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var tracker = new MagpieRouteTracker(time);
        var entry = tracker.Start("fp-session");
        entry.Id.Should().Be(1);
        tracker.Find(entry.Id).Should().BeSameAs(entry);
        tracker.FindBySession("fp-session").Should().BeSameAs(entry);
        entry.Done.Should().BeFalse();

        entry.Complete("workbuddy", "workbuddy/claude-sonnet", 200, "alice@example.com",
            "workbuddy/alice@example.com");
        var payload = JsonSerializer.SerializeToNode(MagpieGatewayEndpoints.RoutePayload(entry))!.AsObject();
        payload["id"]!.GetValue<long>().Should().Be(1);
        payload["model"]!.GetValue<string>().Should().Be("workbuddy/claude-sonnet");
        payload["provider"]!.GetValue<string>().Should().Be("workbuddy");
        foreach (var route in new[] { payload, payload["route"]!.AsObject() })
        {
            var tries = route["tries"]!.AsArray();
            tries.Should().HaveCount(1);
            tries[0]!["done"]!.GetValue<bool>().Should().BeTrue();
            tries[0]!["status"]!.GetValue<int>().Should().Be(200);
            tries[0]!["model"]!.GetValue<string>().Should().Be("workbuddy/claude-sonnet");
            tries[0]!["who"]!.GetValue<string>().Should().Be("alice@example.com");
            tries[0]!["account"]!.GetValue<string>().Should().Be("workbuddy/alice@example.com");
        }

        time.Advance(TimeSpan.FromMinutes(11));
        tracker.Find(entry.Id).Should().BeNull();
        tracker.FindBySession("fp-session").Should().BeNull();
    }

    [TestMethod]
    public async Task DownstreamApiKeyAllowsOnlyLoopbackGatewayV1Requests()
    {
        var auth = new AuthOptions { ApiKey = new ApiKeyOptions { Enabled = true, Key = "sk-test-key" } };
        var monitor = new Mock<IOptionsMonitor<AuthOptions>>();
        monitor.SetupGet(item => item.CurrentValue).Returns(auth);
        using var apiKeys = new ApiKeyService(monitor.Object);
        var admin = new AdminAuthService(monitor.Object, new PasswordHasher(), NullLogger<AdminAuthService>.Instance);
        var gateway = new MagpieGatewayAccess { Port = 45678 };
        using var services = new ServiceCollection()
            .AddSingleton(gateway)
            .AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance)
            .BuildServiceProvider();
        var nextCalls = 0;
        var middleware = new DownstreamApiKeyMiddleware(_ => { nextCalls++; return Task.CompletedTask; },
            monitor.Object, apiKeys, admin);

        DefaultHttpContext Create(string path, int localPort, IPAddress remote, string? forwardedFor = null,
            string? authorization = null)
        {
            var context = new DefaultHttpContext();
            context.Request.Path = path;
            context.Connection.LocalPort = localPort;
            context.Connection.RemoteIpAddress = remote;
            context.RequestServices = services;
            RawConnection.Capture(context);
            if (forwardedFor is not null) context.Request.Headers["X-Forwarded-For"] = forwardedFor;
            if (authorization is not null) context.Request.Headers.Authorization = authorization;
            return context;
        }

        var context = Create("/v1/chat/completions", 45678, IPAddress.Loopback);
        await middleware.InvokeAsync(context);
        context.Response.StatusCode.Should().Be(200);
        nextCalls.Should().Be(1);

        context = Create("/v1/chat/completions", 5242, IPAddress.Loopback);
        await middleware.InvokeAsync(context);
        context.Response.StatusCode.Should().Be(401);
        nextCalls.Should().Be(1);

        context = Create("/v1/chat/completions", 45678, IPAddress.Parse("10.0.0.8"), forwardedFor: "127.0.0.1");
        await middleware.InvokeAsync(context);
        context.Response.StatusCode.Should().Be(401);
        nextCalls.Should().Be(1);

        context = Create("/v1/chat/completions", 45678, IPAddress.Loopback, forwardedFor: "10.0.0.8");
        await middleware.InvokeAsync(context);
        context.Response.StatusCode.Should().Be(200);
        nextCalls.Should().Be(2);

        context = Create("/mcp", 45678, IPAddress.Loopback);
        await middleware.InvokeAsync(context);
        context.Response.StatusCode.Should().Be(401);
        nextCalls.Should().Be(2);

        context = Create("/v1/models", 5242, IPAddress.Loopback, authorization: "Bearer sk-test-key");
        await middleware.InvokeAsync(context);
        context.Response.StatusCode.Should().Be(200);
        nextCalls.Should().Be(3);
    }

    private static IEnumerable<string> Strings(JsonNode? node) =>
        node!.AsArray().Select(item => item!.GetValue<string>());

    private static Account MakeAccount(string platform, string id, string authJson,
        ResourceState state = ResourceState.Active, string? label = null)
    {
        using var document = JsonDocument.Parse(authJson);
        return new Account
        {
            Id = id,
            PluginKey = "plugin",
            Platform = platform,
            Label = label,
            Credential = new MagpieCredential(id, document.RootElement.Clone()),
            Status = new ResourceStatus { State = state }
        };
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
