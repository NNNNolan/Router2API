using System.Text.Json;
using System.Text.Json.Nodes;
using Router.Contracts.Domain;
using Router.Contracts.Pipeline;
using Router.Contracts.Plugins;
using Router.Host.Plugins.JavaScript;
using Router.Infrastructure.Services;

namespace Router.Host.Plugins.Magpie;

[CredentialSchema(CredentialKind.Magpie)]
internal sealed class MagpiePlatformTerminal(MagpieHost host, string platform, TimeSpan idle) : IPlatformTerminal
{
    public async Task<CredentialValidationResult> ValidateCredentialAsync(Credential credential, CancellationToken cancellationToken)
    {
        if (credential is not MagpieCredential auth) return new(false, "请从 Magpie 登录入口关联账号。");
        var key = MagpieAccounts.Key(platform, auth.RouterAccountId);
        if (!HasAccount(await host.ProviderAsync(platform, false, cancellationToken), key)) return new(false, "账号未启用或已退出登录。");
        try
        {
            var client = await host.ClientAsync(cancellationToken);
            var result = await client.CallAsync("check", new JsonObject { ["provider"] = platform, ["account"] = key }, cancellationToken);
            return string.IsNullOrEmpty(result?["refused"]?.ToString()) ? new(true) : new(false, "上游拒绝了该账号。");
        }
        catch (PluginHostException) { return new(false, "无法验证上游账号，请检查网络和授权状态。"); }
    }

    private static bool HasAccount(JsonObject provider, string key) =>
        provider["accounts"]?.AsArray().Any(a => a?["key"]?.ToString() == key) == true;

    public async Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(ModelQueryContext context, CancellationToken cancellationToken)
    {
        var provider = await host.ProviderAsync(platform, context.ForceRefresh, cancellationToken);
        if (!string.IsNullOrWhiteSpace(provider["listError"]?.ToString()))
            throw new InvalidOperationException("Magpie 上游模型查询失败，请检查登录状态和网络。");
        return provider["models"]!.AsArray().OfType<JsonObject>().Select(m => new ModelDescriptor(
            m["id"]!.GetValue<string>(), (m["name"] ?? m["id"])!.GetValue<string>(), m["context"]?.GetValue<int>() ?? 0,
            InputLimit: m["input"]?.GetValue<int>() ?? 0, OutputLimit: m["output"]?.GetValue<int>() ?? 0,
            SupportsReasoning: m["reasoning"]?.GetValue<bool>() == true)
        {
            PreferredEndpoint = PreferredEndpoint(m),
            IsFree = m["free"]?.GetValue<bool>() == true
        }).ToArray();
    }

    private static string? PreferredEndpoint(JsonObject model)
    {
        if (model["outputs"] is JsonArray outputs && outputs.Count == 1 && outputs[0]?.ToString() == "audio")
            return "/v1/audio/speech";
        return model["npm"]?.ToString() switch
        {
            "@ai-sdk/anthropic" => "/v1/messages",
            "@ai-sdk/openai-compatible" => "/v1/chat/completions",
            "@ai-sdk/openai" => "/v1/responses",
            _ => null
        };
    }

    public async Task<PluginInvocationResult> InvokeAsync(PluginAttemptContext context)
    {
        var token = context.CancellationToken;
        var request = context.Request;
        if (request.Endpoint is not ("/v1/chat/completions" or "/v1/responses" or "/v1/messages" or "/v1/audio/speech") ||
            request.OriginalBody is not { ValueKind: JsonValueKind.Object } original)
            return Error(400, "Magpie 需要 Chat Completions、Responses、Messages 或 Speech 原始请求。");
        try
        {
            var provider = await host.ProviderAsync(platform, false, token);
            var key = MagpieAccounts.Key(platform, context.Account.Id);
            if (context.Account.Credential is not MagpieCredential || !HasAccount(provider, key))
                return Error(401, "Magpie 账号未关联，请重新登录。");
            var model = provider["models"]!.AsArray().OfType<JsonObject>().FirstOrDefault(m => m["id"]?.ToString() == request.Model);
            // 这些提供方的模型只接受各自声明的原生协议，调用方换端点不会得到转换。
            var nativeProtocolOnly = platform is "workbuddy" or "workbuddy-ai" or "opencode-zen-free";
            if (nativeProtocolOnly && model is not null && PreferredEndpoint(model) is { } expected && request.Endpoint != expected)
                return Error(400, $"该模型请使用 {expected} 端点。");
            // WorkBuddy 两个站点的文本模型都只接受流式请求，具体协议由模型声明。
            var workBuddy = platform is "workbuddy" or "workbuddy-ai";
            var collectStream = workBuddy && !request.Stream && request.Endpoint is "/v1/chat/completions" or "/v1/messages";
            var upstream = model?["apiId"]?.ToString();
            if (string.IsNullOrWhiteSpace(upstream)) upstream = request.Model;
            var npm = (model?["npm"] ?? provider["npm"])?.ToString();
            var proxy = await ((PluginHttpClient)context.HttpClient).BindExternalTransportAsync(token);
            var client = await host.ClientAsync(token);
            var loader = await client.CallAsync("load", new JsonObject
            {
                ["provider"] = platform, ["account"] = key, ["proxy"] = proxy
            }, token);
            var endpoint = new[] { loader?["baseURL"], model?["url"], provider["api"] }
                .Select(n => n?.ToString()).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                return Error(502, "Magpie 提供方未返回有效的上游地址。");
            var url = endpoint!.TrimEnd('/') + request.Endpoint[3..];
            var headers = new Dictionary<string, string> { ["content-type"] = "application/json" };
            if (request.Endpoint == "/v1/messages") headers["anthropic-version"] = "2023-06-01";
            var body = JsonSerializer.SerializeToNode(original)!.AsObject();
            body["model"] = upstream;
            if (collectStream) body["stream"] = true;
            var response = await client.FetchAsync(new HostFetchRequest(platform, key, upstream, npm, url, "POST",
                headers, JsonSerializer.SerializeToUtf8Bytes(body), null, proxy), token);
            return await ReadResponseAsync(response, context, collectStream);
        }
        catch (PluginHostException) { return Error(502, "Magpie 请求失败，请检查运行时及提供方账号。"); }
    }

    private async Task<PluginInvocationResult> ReadResponseAsync(HttpResponseMessage response, PluginAttemptContext context, bool collectStream)
    {
        var source = new JsHttpSource(response, null, null, CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken), idle);
        var transferred = false;
        try
        {
            var status = source.StatusCode;
            var attempt = new PluginAttemptDecision
            {
                FailureKind = response.IsSuccessStatusCode ? PluginFailureKind.None : PluginFailureKind.Upstream,
                ReasonCode = "magpie_response"
            }.ToResult(status);
            if (response.IsSuccessStatusCode && (context.Request.Stream ||
                string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)))
            {
                context.NotifyUpstreamResponseStarted?.Invoke();
                var stream = await source.OpenStreamAsync(context.CancellationToken);
                if (collectStream)
                {
                    var completion = await MagpieCompletion.ReadAsync(stream, context.Request, idle, context.CancellationToken);
                    return new(new AdapterResponse { StatusCode = status, Completion = completion }, attempt);
                }
                var raw = PluginResponseLifetime.Ensure(new AdapterResponse
                {
                    StatusCode = status, IsStreaming = true, IsRawPassthrough = true, ContentType = source.ContentType,
                    RawStream = source.ReadRawAsync(stream, context.CancellationToken)
                });
                ((PluginResponseLifetime)raw.Lifetime!).AddResource(() => { source.Dispose(); return ValueTask.CompletedTask; });
                transferred = true;
                return new(raw, attempt);
            }
            var bytes = await source.ReadBufferAsync(32 << 20, context.CancellationToken);
            return new(new AdapterResponse
            {
                StatusCode = status, IsRawPassthrough = true, RawContent = bytes, ContentType = source.ContentType
            }, attempt);
        }
        catch (InvalidDataException e) when (collectStream) { return Error(502, e.Message); }
        catch (Exception e) when (collectStream && e is IOException or JsonException or InvalidOperationException or FormatException or System.Text.DecoderFallbackException)
        {
            return Error(502, "Magpie 上游流式响应中断或格式无效。");
        }
        finally { if (!transferred) source.Dispose(); }
    }

    private static PluginInvocationResult Error(int status, string message) =>
        new(new AdapterResponse { StatusCode = status, Error = message },
            new PluginAttemptDecision { FailureKind = PluginFailureKind.Plugin, ReasonCode = "magpie_error" }.ToResult(status));
}
