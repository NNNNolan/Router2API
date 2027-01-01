using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using Router.Contracts.Domain;
using Router.Contracts.Pipeline;
using Router.Contracts.Plugins;
using Router.Host.Plugins.JavaScript;
using Router.Infrastructure.Services;

namespace Router.Host.Plugins.Magpie;

internal interface IModelScopeTerminal
{
    Task<bool> AllowsModelAsync(string model, CancellationToken cancellationToken);
}

[CredentialSchema(CredentialKind.Magpie)]
internal sealed class MagpiePlatformTerminal(
    MagpieHost host,
    string pluginKey,
    string platform,
    TimeSpan idle,
    PluginModelCooldownStore modelCooldowns,
    MagpieModelFilterStore modelFilters) : IPlatformTerminal, IPluginModelCooldownTerminal, IModelScopeTerminal
{
    private static readonly TimeSpan DefaultCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinimumCooldown = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumCooldown = TimeSpan.FromDays(30);
    private static readonly string[] TextEndpoints =
        ["/v1/chat/completions", "/v1/responses", "/v1/messages"];

    public async Task<bool> AllowsModelAsync(string model, CancellationToken cancellationToken)
        => (await modelFilters.GetAsync(pluginKey, platform, cancellationToken)).Allows(model);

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
        var filter = await modelFilters.GetAsync(pluginKey, platform, cancellationToken);
        var providerNpm = provider["npm"]?.ToString();
        return ApplyFilter(provider["models"]!.AsArray().OfType<JsonObject>()
            .Select(model => Describe(model, providerNpm)), filter);
    }

    internal static IReadOnlyList<ModelDescriptor> ApplyFilter(IEnumerable<ModelDescriptor> models, MagpieModelFilter filter)
    {
        var available = models.ToArray();
        if (filter.NoModels) return [];
        if (filter.Models.Length == 0) return available;
        return filter.Models
            .Select(id => available.FirstOrDefault(model => string.Equals(model.Id, id, StringComparison.Ordinal)))
            .OfType<ModelDescriptor>()
            .ToArray();
    }

    private static ModelDescriptor Describe(JsonObject m, string? providerNpm) => new(
            m["id"]!.GetValue<string>(), (m["name"] ?? m["id"])!.GetValue<string>(), m["context"]?.GetValue<int>() ?? 0,
            InputLimit: m["input"]?.GetValue<int>() ?? 0, OutputLimit: m["output"]?.GetValue<int>() ?? 0,
            SupportsReasoning: m["reasoning"]?.GetValue<bool>() == true)
        {
            PreferredEndpoint = PreferredEndpoint(m, providerNpm),
            IsFree = m["free"]?.GetValue<bool>() == true
        };

    private static string? PreferredEndpoint(JsonObject? model, string? providerNpm = null)
    {
        if (model is null) return null;
        if (model["outputs"] is JsonArray outputs && outputs.Count == 1 && outputs[0]?.ToString() == "audio")
            return "/v1/audio/speech";
        return EndpointForNpm(model["npm"]?.ToString())
            ?? EndpointForNpm(model["provider"]?["npm"]?.ToString())
            ?? EndpointForNpm(providerNpm);
    }

    internal static string ResolveUpstreamEndpoint(
        JsonObject? model,
        string? providerNpm,
        string requestedEndpoint)
    {
        var preferred = PreferredEndpoint(model, providerNpm);
        if (preferred is null || preferred == "/v1/audio/speech") return preferred ?? requestedEndpoint;

        var supported = new HashSet<string>(StringComparer.Ordinal) { preferred };
        AddEndpoint(supported, model?["npm"]?.ToString());
        AddEndpoint(supported, model?["provider"]?["npm"]?.ToString());
        if (model?["also"] is JsonArray also)
            foreach (var item in also)
                AddEndpoint(supported, item?.ToString());
        return supported.Contains(requestedEndpoint) ? requestedEndpoint : preferred;
    }

    private static void AddEndpoint(HashSet<string> endpoints, string? npm)
    {
        if (EndpointForNpm(npm) is { } endpoint) endpoints.Add(endpoint);
    }

    internal static string? NpmForEndpoint(JsonObject? model, string? providerNpm, string endpoint)
    {
        var candidates = new List<string?>
        {
            model?["npm"]?.ToString(),
            model?["provider"]?["npm"]?.ToString()
        };
        if (model?["also"] is JsonArray also)
            candidates.AddRange(also.Select(item => item?.ToString()));
        candidates.Add(providerNpm);
        return candidates.FirstOrDefault(npm => EndpointForNpm(npm) == endpoint);
    }

    private static string? EndpointForNpm(string? npm) => npm switch
        {
            "@ai-sdk/anthropic" => "/v1/messages",
            "@ai-sdk/openai-compatible" => "/v1/chat/completions",
            "@ai-sdk/openai" => "/v1/responses",
            _ => null
        };

    public async Task<PluginInvocationResult> InvokeAsync(PluginAttemptContext context)
    {
        var token = context.CancellationToken;
        var request = context.Request;
        if (request.Endpoint is not ("/v1/chat/completions" or "/v1/responses" or "/v1/messages" or "/v1/audio/speech") ||
            request.OriginalBody is not { ValueKind: JsonValueKind.Object } original)
            return Error(400, "Magpie 需要 Chat Completions、Responses、Messages 或 Speech 原始请求。");
        try
        {
            var filter = await modelFilters.GetAsync(pluginKey, platform, token);
            if (CheckModelFilter(request.Model, filter) is { } blocked) return blocked;
            var provider = await host.ProviderAsync(platform, false, token);
            var key = MagpieAccounts.Key(platform, context.Account.Id);
            if (context.Account.Credential is not MagpieCredential || !HasAccount(provider, key))
                return Error(401, "Magpie 账号未关联，请重新登录。");
            var model = provider["models"]!.AsArray().OfType<JsonObject>().FirstOrDefault(m => m["id"]?.ToString() == request.Model);
            var upstream = model?["apiId"]?.ToString();
            if (string.IsNullOrWhiteSpace(upstream)) upstream = request.Model;
            var providerNpm = provider["npm"]?.ToString();
            var targetEndpoint = ResolveUpstreamEndpoint(model, providerNpm, request.Endpoint);
            if (targetEndpoint == "/v1/audio/speech" && request.Endpoint != targetEndpoint)
                return Error(400, "音频模型只支持 /v1/audio/speech 端点。");
            if (request.Endpoint == "/v1/audio/speech" && targetEndpoint != request.Endpoint)
                return Error(400, "当前模型不支持 /v1/audio/speech 端点。");
            var convert = targetEndpoint != request.Endpoint;
            if (convert && !TextEndpoints.Contains(targetEndpoint))
                return Error(400, $"Magpie 模型声明的端点 {targetEndpoint} 暂不支持自动转换。");

            // WorkBuddy 两个站点的文本模型都只接受流式请求，具体协议由模型声明。
            var workBuddy = platform is "workbuddy" or "workbuddy-ai";
            var upstreamStream = request.Stream || (workBuddy && TextEndpoints.Contains(targetEndpoint));
            var collectStream = !request.Stream && workBuddy && TextEndpoints.Contains(request.Endpoint);
            var npm = NpmForEndpoint(model, providerNpm, targetEndpoint)
                ?? (model?["npm"] ?? model?["provider"]?["npm"] ?? provider["npm"])?.ToString();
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
            var url = endpoint!.TrimEnd('/') + targetEndpoint[3..];
            var headers = new Dictionary<string, string> { ["content-type"] = "application/json" };
            if (targetEndpoint == "/v1/messages") headers["anthropic-version"] = "2023-06-01";
            JsonObject body;
            if (convert)
            {
                try
                {
                    body = MagpieProtocolRequest.Build(
                        request, upstream, targetEndpoint, upstreamStream,
                        model?["output"]?.GetValue<int>() ?? 0);
                }
                catch (Exception exception) when (exception is NotSupportedException or JsonException or InvalidOperationException or FormatException)
                {
                    return Error(400, exception.Message);
                }
            }
            else
            {
                body = JsonSerializer.SerializeToNode(original)!.AsObject();
                body["model"] = upstream;
                if (upstreamStream) body["stream"] = true;
            }
            var response = await client.FetchAsync(new HostFetchRequest(platform, key, upstream, npm, url, "POST",
                headers, JsonSerializer.SerializeToUtf8Bytes(body), null, proxy), token);
            return await ReadResponseAsync(
                response, context, idle, modelCooldowns, collectStream,
                convert ? targetEndpoint : null);
        }
        catch (PluginHostException) { return Error(502, "Magpie 请求失败，请检查运行时及提供方账号。"); }
    }

    internal static async Task<PluginInvocationResult> ReadResponseAsync(
        HttpResponseMessage response,
        PluginAttemptContext context,
        TimeSpan idle,
        PluginModelCooldownStore modelCooldowns,
        bool collectStream,
        string? upstreamEndpoint = null)
    {
        var source = new JsHttpSource(response, null, null, CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken), idle);
        var transferred = false;
        var convert = upstreamEndpoint is not null && upstreamEndpoint != context.Request.Endpoint;
        try
        {
            var status = source.StatusCode;
            var now = DateTimeOffset.UtcNow;
            var action = ClassifyResponse(response, now);
            if (action.ModelCooldown is { } modelCooldown)
                await modelCooldowns.SetAsync(
                    context.PluginKey, context.PlatformName, context.Request.Model, context.Account.Id,
                    now.Add(modelCooldown), action.Decision.ReasonCode, context.CancellationToken);
            var attempt = action.Decision.ToResult(status);
            if (convert && !response.IsSuccessStatusCode)
            {
                var errorBody = await source.ReadBufferAsync(32 << 20, context.CancellationToken);
                return ConvertedError(errorBody, status, attempt);
            }
            var eventStream = string.Equals(
                response.Content.Headers.ContentType?.MediaType, "text/event-stream",
                StringComparison.OrdinalIgnoreCase);
            if (response.IsSuccessStatusCode && (eventStream || (!convert && context.Request.Stream)))
            {
                context.NotifyUpstreamResponseStarted?.Invoke();
                var stream = await source.OpenStreamAsync(context.CancellationToken);
                if (convert)
                {
                    if (context.Request.Stream)
                    {
                        var transformed = PluginResponseLifetime.Ensure(new AdapterResponse
                        {
                            StatusCode = status,
                            IsStreaming = true,
                            Stream = MagpieProtocolResponse.ReadChunksAsync(
                                stream, upstreamEndpoint!, context.Request.Model, idle, context.CancellationToken)
                        });
                        ((PluginResponseLifetime)transformed.Lifetime!).AddResource(() =>
                        {
                            source.Dispose();
                            return ValueTask.CompletedTask;
                        });
                        transferred = true;
                        return new(transformed, attempt);
                    }
                    var completion = await MagpieProtocolResponse.ReadCompletionAsync(
                        stream, upstreamEndpoint!, context.Request.Model, idle, context.CancellationToken);
                    return new(new AdapterResponse { StatusCode = status, Completion = completion }, attempt);
                }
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
            if (convert)
            {
                var completion = MagpieProtocolResponse.ParseJson(bytes, upstreamEndpoint!, context.Request.Model);
                if (context.Request.Stream)
                {
                    context.NotifyUpstreamResponseStarted?.Invoke();
                    return new(PluginResponseLifetime.Ensure(new AdapterResponse
                    {
                        StatusCode = status,
                        IsStreaming = true,
                        Stream = MagpieProtocolResponse.CompletionChunks(completion, context.CancellationToken)
                    }), attempt);
                }
                return new(new AdapterResponse { StatusCode = status, Completion = completion }, attempt);
            }
            return new(new AdapterResponse
            {
                StatusCode = status, IsRawPassthrough = true, RawContent = bytes, ContentType = source.ContentType
            }, attempt);
        }
        catch (InvalidDataException e) when (collectStream || convert) { return Error(502, e.Message); }
        catch (Exception e) when ((collectStream || convert) &&
            e is IOException or JsonException or InvalidOperationException or FormatException or DecoderFallbackException or TimeoutException)
        {
            return Error(502, "Magpie 上游流式响应中断或格式无效。");
        }
        finally { if (!transferred) source.Dispose(); }
    }

    private static PluginInvocationResult ConvertedError(
        byte[] body,
        int status,
        PluginAttemptResult attempt)
    {
        string? message = null;
        string? errorType = null;
        try
        {
            if (JsonNode.Parse(body) is JsonObject root)
            {
                var error = root["error"] as JsonObject ?? root["response"]?["error"] as JsonObject ?? root;
                message = StringValue(error["message"]);
                errorType = StringValue(error["type"]) ?? StringValue(error["code"]);
            }
        }
        catch (JsonException)
        {
            // 非 JSON 错误正文仍按当前调用协议返回，不把上游原始协议泄漏给客户端。
        }
        if (string.IsNullOrWhiteSpace(message))
        {
            var text = Encoding.UTF8.GetString(body).Trim();
            message = text.Length == 0 ? $"Magpie 上游返回 HTTP {status}。" : text;
        }
        if (message.Length > 2048) message = message[..2048];
        return new(new AdapterResponse
        {
            StatusCode = status,
            Error = message,
            ErrorType = string.IsNullOrWhiteSpace(errorType) ? "upstream_error" : errorType
        }, attempt);
    }

    private static string? StringValue(JsonNode? value)
        => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;

    private static PluginInvocationResult Error(int status, string message) =>
        new(new AdapterResponse { StatusCode = status, Error = message },
            new PluginAttemptDecision { FailureKind = PluginFailureKind.Plugin, ReasonCode = "magpie_error" }.ToResult(status));

    internal static PluginInvocationResult? CheckModelFilter(string model, MagpieModelFilter filter)
    {
        if (filter.Allows(model)) return null;
        var message = $"模型 {model} 未在 Magpie 订阅中开放。";
        return new(new AdapterResponse { StatusCode = 403, Error = message, ErrorType = "magpie_model_filtered" },
            new PluginAttemptDecision
            {
                FailureKind = PluginFailureKind.Upstream,
                Retry = PluginRetryAction.None,
                ReasonCode = "magpie_model_filtered"
            }.ToResult(403, message));
    }

    internal static MagpieResponseAction ClassifyResponse(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.IsSuccessStatusCode)
            return new(new PluginAttemptDecision { FailureKind = PluginFailureKind.None, ReasonCode = "magpie_response" });

        var status = (int)response.StatusCode;
        if (status == 401 && IsSignInRefreshKept(response))
            return new(new PluginAttemptDecision
            {
                FailureKind = PluginFailureKind.InvalidCredential,
                Retry = PluginRetryAction.NextAttempt,
                ReasonCode = "magpie_sign_in_refresh"
            });
        if (status is 401 or 403 or 429)
        {
            var reasonCode = status switch
            {
                401 => "magpie_sign_in_rejected",
                403 => "magpie_forbidden",
                _ => "magpie_rate_limited"
            };
            return new(new PluginAttemptDecision
            {
                FailureKind = status == 401 ? PluginFailureKind.InvalidCredential : PluginFailureKind.Upstream,
                Retry = PluginRetryAction.NextAttempt,
                ReasonCode = reasonCode
            }, CooldownDelay(response, now));
        }
        if (status is 408 or 425 or >= 500)
            return new(new PluginAttemptDecision
            {
                FailureKind = PluginFailureKind.Upstream,
                Retry = PluginRetryAction.NextAttempt,
                ReasonCode = "magpie_upstream_unavailable"
            });
        return new(new PluginAttemptDecision { FailureKind = PluginFailureKind.Upstream, ReasonCode = "magpie_response" });
    }

    private static bool IsSignInRefreshKept(HttpResponseMessage response) =>
        response.Headers.TryGetValues("x-magpie-sign-in", out var values)
            ? values.SelectMany(value => value.Split(',')).Select(value => value.Trim())
                .Any(value => string.Equals(value, "kept", StringComparison.OrdinalIgnoreCase))
            : false;

    private static TimeSpan CooldownDelay(HttpResponseMessage response, DateTimeOffset now)
    {
        var requested = response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - now,
            _ => (TimeSpan?)null
        };
        if (requested is null || requested <= TimeSpan.Zero) return DefaultCooldown;
        if (requested < MinimumCooldown) return MinimumCooldown;
        return requested > MaximumCooldown ? MaximumCooldown : requested.Value;
    }
}

internal sealed record MagpieResponseAction(PluginAttemptDecision Decision, TimeSpan? ModelCooldown = null);
