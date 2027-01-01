using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Router.Contracts.Domain;
using Router.Infrastructure.Services;

namespace Router.Host.Plugins.Magpie;

/// <summary>把 Chat、Responses、Anthropic Messages 的原生响应统一为宿主适配事件。</summary>
internal static class MagpieProtocolResponse
{
    private const int MaximumResponseBytes = 32 << 20;

    public static async IAsyncEnumerable<StreamChunk> ReadChunksAsync(
        Stream stream,
        string upstreamEndpoint,
        string model,
        TimeSpan idle,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var decoder = new Decoder(upstreamEndpoint);
        var remainingBytes = MaximumResponseBytes;
        await foreach (var item in SseFrameReader.ReadAsync(
                           stream, idleTimeout: idle, cancellationToken: cancellationToken))
        {
            if (item.IsComment)
            {
                yield return default;
                continue;
            }
            if (item.Event == "error")
            {
                yield return ErrorChunk(ParseError(item.Data), "upstream_stream_error");
                yield break;
            }
            if (string.IsNullOrWhiteSpace(item.Data)) continue;

            remainingBytes -= Encoding.UTF8.GetByteCount(item.Data);
            if (remainingBytes < 0)
                throw new InvalidDataException("Magpie 流式响应超过 32 MiB 上限。");

            foreach (var chunk in decoder.Read(item))
            {
                if (chunk is { Error: not null })
                {
                    yield return chunk.Value;
                    yield break;
                }
                if (chunk is { } value) yield return value;
            }
            if (!decoder.Done) continue;
            yield break;
        }

        if (!decoder.Done)
            throw new InvalidDataException("Magpie 上游流提前结束，未收到结束标记。");
    }

    public static async Task<AdapterCompletion> ReadCompletionAsync(
        Stream stream,
        string upstreamEndpoint,
        string model,
        TimeSpan idle,
        CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var signature = new StringBuilder();
        var tools = new SortedDictionary<int, ToolAccumulator>();
        var remainingBytes = MaximumResponseBytes;
        Usage? usage = null;
        string? finish = null;

        await foreach (var chunk in ReadChunksAsync(stream, upstreamEndpoint, model, idle, cancellationToken))
        {
            if (chunk == default) continue;
            if (chunk.Error is { } error) throw new InvalidDataException(error);
            Append(text, chunk.Delta, ref remainingBytes);
            Append(reasoning, chunk.ReasoningDelta, ref remainingBytes);
            Append(signature, chunk.ReasoningSignature, ref remainingBytes);
            usage = chunk.Usage ?? usage;
            finish = chunk.FinishReason ?? finish;
            foreach (var call in chunk.ToolCalls ?? [])
            {
                if (!tools.TryGetValue(call.Index, out var tool))
                    tools[call.Index] = tool = new ToolAccumulator();
                tool.Id ??= call.Id;
                tool.Name ??= call.Name;
                Append(tool.Arguments, call.Arguments, ref remainingBytes);
            }
        }

        if (string.IsNullOrEmpty(finish))
            throw new InvalidDataException("Magpie 上游流缺少完成原因。");
        if (tools.Values.Any(tool => string.IsNullOrWhiteSpace(tool.Name)))
            throw new InvalidDataException("Magpie 工具调用缺少名称。");
        return new AdapterCompletion(
            model,
            text.Length == 0 ? null : text.ToString(),
            finish,
            usage,
            tools.Select(pair =>
            {
                var arguments = pair.Value.Arguments.ToString();
                if (arguments.Length == 0 && finish == "tool_use") arguments = "{}";
                return new AdapterToolCall(pair.Key, pair.Value.Id, pair.Value.Name, arguments);
            }).ToArray(),
            reasoning.Length == 0 ? null : reasoning.ToString(),
            signature.Length == 0 ? null : signature.ToString());
    }

    public static AdapterCompletion ParseJson(byte[] body, string upstreamEndpoint, string model)
    {
        if (body.Length > MaximumResponseBytes)
            throw new InvalidDataException("Magpie 非流式响应超过 32 MiB 上限。");
        JsonObject root;
        try
        {
            root = JsonNode.Parse(body) as JsonObject
                ?? throw new InvalidDataException("Magpie 上游返回了无效 JSON 响应。");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Magpie 上游返回了无效 JSON 响应。");
        }
        if (root["error"] is not null || root["type"]?.GetValue<string>() == "error")
            throw new InvalidDataException(ParseError(root.ToJsonString()));

        return upstreamEndpoint switch
        {
            "/v1/chat/completions" => ParseChat(root, model),
            "/v1/responses" => ParseResponses(root, model),
            "/v1/messages" => ParseMessages(root, model),
            _ => throw new NotSupportedException($"Magpie 不支持解析 {upstreamEndpoint} 响应。")
        };
    }

    public static async IAsyncEnumerable<StreamChunk> CompletionChunks(
        AdapterCompletion completion,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        yield return new StreamChunk(null, Role: "assistant");
        if (!string.IsNullOrEmpty(completion.ReasoningContent))
            yield return new StreamChunk(null, ReasoningDelta: completion.ReasoningContent);
        if (!string.IsNullOrEmpty(completion.ReasoningSignature))
            yield return new StreamChunk(null, ReasoningSignature: completion.ReasoningSignature);
        if (completion.Content is { } content) yield return new StreamChunk(content);
        if (completion.ToolCalls is { Count: > 0 } calls)
            yield return new StreamChunk(null, ToolCalls: calls
                .Select(call => new ToolCallDelta(call.Index, call.Id, "function", call.Name, call.Arguments))
                .ToArray());
        if (completion.Usage is { } usage) yield return new StreamChunk(null, Usage: usage);
        yield return new StreamChunk(null, completion.FinishReason);
        await Task.CompletedTask;
    }

    private static AdapterCompletion ParseChat(JsonObject root, string model)
    {
        if (root["choices"] is not JsonArray { Count: 1 } choices
            || choices[0] is not JsonObject choice
            || (choice["index"]?.GetValue<int>() ?? 0) != 0)
            throw new InvalidDataException("Magpie Chat 响应必须包含单个候选回复。");
        var message = choice["message"] as JsonObject
            ?? throw new InvalidDataException("Magpie Chat 响应缺少 message。");
        var finish = choice["finish_reason"]?.GetValue<string>();
        if (string.IsNullOrEmpty(finish))
            throw new InvalidDataException("Magpie Chat 响应缺少 finish_reason。");

        var tools = new List<AdapterToolCall>();
        var fallback = 0;
        foreach (var item in message["tool_calls"] as JsonArray ?? [])
        {
            if (item is not JsonObject call) throw new InvalidDataException("Magpie 工具调用格式无效。");
            var function = call["function"] as JsonObject;
            var name = function?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException("Magpie 工具调用缺少名称。");
            tools.Add(new AdapterToolCall(
                call["index"]?.GetValue<int>() ?? fallback++,
                call["id"]?.GetValue<string>(),
                name,
                ReadArguments(function?["arguments"])));
        }
        return new AdapterCompletion(
            model,
            JoinText(ReadText(message["content"]), ReadText(message["refusal"])),
            finish,
            ReadUsage(root["usage"]),
            tools.Count == 0 ? null : tools,
            ReadText(message["reasoning_content"]) ?? ReadText(message["reasoning"]),
            ReadText(message["reasoning_signature"]));
    }

    private static AdapterCompletion ParseMessages(JsonObject root, string model)
    {
        var finish = root["stop_reason"]?.GetValue<string>();
        if (string.IsNullOrEmpty(finish))
            throw new InvalidDataException("Magpie Messages 响应缺少 stop_reason。");
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var signature = new StringBuilder();
        var tools = new List<AdapterToolCall>();
        var content = root["content"] as JsonArray ?? [];
        for (var index = 0; index < content.Count; index++)
        {
            if (content[index] is not JsonObject block) continue;
            switch (block["type"]?.GetValue<string>())
            {
                case "text":
                    text.Append(ReadText(block["text"]));
                    break;
                case "thinking":
                    reasoning.Append(ReadText(block["thinking"]));
                    signature.Append(ReadText(block["signature"]));
                    break;
                case "tool_use":
                    if (string.IsNullOrWhiteSpace(block["name"]?.GetValue<string>()))
                        throw new InvalidDataException("Magpie 工具调用缺少名称。");
                    tools.Add(new AdapterToolCall(
                        index,
                        block["id"]?.GetValue<string>(),
                        block["name"]?.GetValue<string>(),
                        block["input"]?.ToJsonString()));
                    break;
            }
        }
        return new AdapterCompletion(
            model,
            text.Length == 0 ? null : text.ToString(),
            finish,
            ReadUsage(root["usage"]),
            tools.Count == 0 ? null : tools,
            reasoning.Length == 0 ? null : reasoning.ToString(),
            signature.Length == 0 ? null : signature.ToString());
    }

    private static AdapterCompletion ParseResponses(JsonObject root, string model)
    {
        var status = root["status"]?.GetValue<string>();
        if (status == "failed") throw new InvalidDataException(ParseError(root.ToJsonString()));
        if (status == "cancelled") throw new InvalidDataException("Magpie Responses 请求已取消。");
        if (status is not ("completed" or "incomplete"))
            throw new InvalidDataException(
                $"Magpie Responses 响应状态 {status ?? "(missing)"} 未完成。");
        var reason = status == "incomplete"
            ? root["incomplete_details"]?["reason"]?.GetValue<string>()
            : null;
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var tools = new List<AdapterToolCall>();
        var fallback = 0;
        foreach (var item in root["output"] as JsonArray ?? [])
        {
            if (item is not JsonObject output) continue;
            switch (output["type"]?.GetValue<string>())
            {
                case "message":
                    foreach (var part in output["content"] as JsonArray ?? [])
                    {
                        if (part is JsonObject block)
                            text.Append(JoinText(ReadText(block["text"]), ReadText(block["refusal"])));
                    }
                    break;
                case "reasoning":
                    foreach (var part in output["summary"] as JsonArray ?? [])
                        if (part is JsonObject block) reasoning.Append(ReadText(block["text"]));
                    foreach (var part in output["content"] as JsonArray ?? [])
                        if (part is JsonObject block) reasoning.Append(ReadText(block["text"]));
                    break;
                case "function_call":
                    if (string.IsNullOrWhiteSpace(output["name"]?.GetValue<string>()))
                        throw new InvalidDataException("Magpie 工具调用缺少名称。");
                    tools.Add(new AdapterToolCall(
                        fallback++,
                        output["call_id"]?.GetValue<string>(),
                        output["name"]?.GetValue<string>(),
                        ReadArguments(output["arguments"])));
                    break;
                case "custom_tool_call":
                    if (string.IsNullOrWhiteSpace(output["name"]?.GetValue<string>()))
                        throw new InvalidDataException("Magpie 工具调用缺少名称。");
                    tools.Add(new AdapterToolCall(
                        fallback++,
                        output["call_id"]?.GetValue<string>(),
                        output["name"]?.GetValue<string>(),
                        ReadArguments(output["input"])));
                    break;
            }
        }
        return new AdapterCompletion(
            model,
            text.Length == 0 ? null : text.ToString(),
            reason switch
            {
                "max_output_tokens" => "length",
                "content_filter" => "content_filter",
                _ => "stop"
            },
            ReadUsage(root["usage"]),
            tools.Count == 0 ? null : tools,
            reasoning.Length == 0 ? null : reasoning.ToString());
    }

    private static void Append(StringBuilder builder, string? value, ref int remainingBytes)
    {
        if (string.IsNullOrEmpty(value)) return;
        remainingBytes -= Encoding.UTF8.GetByteCount(value);
        if (remainingBytes < 0)
            throw new InvalidDataException("Magpie 聚合响应超过 32 MiB 上限。");
        builder.Append(value);
    }

    private static Usage? ReadUsage(JsonNode? node)
    {
        if (node is not JsonObject usage) return null;
        var input = ReadInt(usage["prompt_tokens"]) ?? ReadInt(usage["input_tokens"]);
        var output = ReadInt(usage["completion_tokens"]) ?? ReadInt(usage["output_tokens"]);
        var total = ReadInt(usage["total_tokens"]) ?? (input is not null && output is not null ? input + output : null);
        return input is not null && output is not null && total is not null
            ? new Usage(input.Value, output.Value, total.Value)
            : null;
    }

    private static int? ReadInt(JsonNode? value)
        => value is JsonValue item && item.TryGetValue<int>(out var result) ? result : null;

    private static string? ReadText(JsonNode? value)
    {
        if (value is null) return null;
        if (value is JsonValue scalar)
        {
            if (scalar.TryGetValue<string>(out var text)) return text;
            return null;
        }
        if (value is JsonArray array)
            return string.Concat(array.Select(ReadText));
        if (value is JsonObject block)
        {
            foreach (var name in new[] { "text", "content", "delta" })
                if (ReadText(block[name]) is { Length: > 0 } text) return text;
        }
        return null;
    }

    private static string? JoinText(params string?[] values)
    {
        var text = string.Concat(values.Where(value => !string.IsNullOrEmpty(value)));
        return text.Length == 0 ? null : text;
    }

    private static string? ReadArguments(JsonNode? value)
        => value switch
        {
            null => null,
            JsonValue scalar when scalar.TryGetValue<string>(out var text) => text,
            _ => value.ToJsonString()
        };

    private static string ParseError(string raw)
    {
        try
        {
            var node = JsonNode.Parse(raw) as JsonObject;
            var error = node?["error"] as JsonObject
                ?? node?["response"]?["error"] as JsonObject
                ?? node?["response"] as JsonObject
                ?? node;
            return ReadText(error?["message"]) is { Length: > 0 } message
                ? message
                : "Magpie 上游返回了流式错误事件。";
        }
        catch (JsonException)
        {
            return "Magpie 上游返回了流式错误事件。";
        }
    }

    private static StreamChunk ErrorChunk(string message, string? type)
        => new(null, Error: message, ErrorType: type);

    private sealed class Decoder(string endpoint)
    {
        private readonly Dictionary<int, ResponsesToolState> _responseTools = [];
        private readonly Dictionary<int, string?> _chatTools = [];
        private string? _finish;
        private int? _inputTokens;
        private int? _outputTokens;
        private bool _responseTextEmitted;
        private bool _responseReasoningEmitted;

        public bool Done { get; private set; }

        public IReadOnlyList<StreamChunk?> Read(SseFrame item)
        {
            if (item.Data == "[DONE]")
            {
                if (endpoint != "/v1/chat/completions")
                    throw new InvalidDataException("Magpie 上游返回了不属于当前协议的结束标记。");
                if (string.IsNullOrEmpty(_finish))
                    throw new InvalidDataException("Magpie 上游流缺少完成原因。");
                ValidateChatTools();
                Done = true;
                return [];
            }

            JsonObject frame;
            try
            {
                frame = JsonNode.Parse(item.Data) as JsonObject
                    ?? throw new InvalidDataException("Magpie 上游返回了无效 JSON 事件。");
            }
            catch (JsonException)
            {
                throw new InvalidDataException("Magpie 上游返回了无效 JSON 事件。");
            }

            if (frame["error"] is not null || frame["type"]?.GetValue<string>() == "error")
                return [ErrorChunk(ParseError(frame.ToJsonString()), "upstream_stream_error")];

            return endpoint switch
            {
                "/v1/chat/completions" => ReadChat(frame),
                "/v1/messages" => ReadMessages(frame, item.Event),
                "/v1/responses" => ReadResponses(frame, item.Event),
                _ => throw new NotSupportedException($"Magpie 不支持解析 {endpoint} 事件。")
            };
        }

        private IReadOnlyList<StreamChunk?> ReadChat(JsonObject frame)
        {
            var usage = ReadUsage(frame["usage"]);
            if (frame["choices"] is not JsonArray { Count: > 0 } choices)
                return usage is null ? [] : [new StreamChunk(null, Usage: usage)];
            if (choices.Count != 1 || choices[0] is not JsonObject choice
                || (choice["index"]?.GetValue<int>() ?? 0) > 0)
                throw new InvalidDataException("Magpie 流式聚合仅支持单个候选回复。");

            var finish = ReadText(choice["finish_reason"]);
            var delta = choice["delta"] as JsonObject ?? choice["message"] as JsonObject;
            var calls = ReadChatTools(delta?["tool_calls"] as JsonArray);
            foreach (var call in calls ?? [])
                if (!_chatTools.TryGetValue(call.Index, out var name) || string.IsNullOrWhiteSpace(name))
                    _chatTools[call.Index] = call.Name;
            if (finish is { Length: > 0 })
            {
                ValidateChatTools();
                _finish = finish;
            }
            var chunk = new StreamChunk(
                JoinText(ReadText(delta?["content"]), ReadText(delta?["refusal"])),
                finish is { Length: > 0 } ? finish : null,
                usage,
                ReadText(delta?["role"]),
                calls,
                ReadText(delta?["reasoning_content"]) ?? ReadText(delta?["reasoning"]),
                ReadText(delta?["reasoning_signature"]));
            return chunk == default ? [] : [chunk];
        }

        private IReadOnlyList<StreamChunk?> ReadMessages(JsonObject frame, string? eventName)
        {
            var type = ReadText(frame["type"]) ?? eventName;
            switch (type)
            {
                case "message_start":
                    ReadMessageUsage(frame["message"]?["usage"]);
                    return [];
                case "content_block_start":
                {
                    var index = BlockIndex(frame);
                    var block = frame["content_block"] as JsonObject ?? [];
                    var blockType = ReadText(block["type"]);
                    var text = ReadText(block["text"]);
                    var thinking = ReadText(block["thinking"]);
                    var signature = ReadText(block["signature"]);
                    ToolCallDelta[]? tools = null;
                    if (blockType == "tool_use")
                    {
                        var name = ReadText(block["name"]);
                        if (string.IsNullOrWhiteSpace(name))
                            throw new InvalidDataException("Magpie 工具调用缺少名称。");
                        var initial = block["input"] is JsonObject { Count: > 0 } input ? input.ToJsonString() : null;
                        tools = [new ToolCallDelta(index, ReadText(block["id"]), "function",
                            name, initial)];
                    }
                    var chunk = new StreamChunk(text, ToolCalls: tools,
                        ReasoningDelta: thinking, ReasoningSignature: signature);
                    return chunk == default ? [] : [chunk];
                }
                case "content_block_delta":
                {
                    var delta = frame["delta"] as JsonObject ?? [];
                    var partial = ReadText(delta["partial_json"]);
                    ToolCallDelta[]? tools = partial is null
                        ? null
                        : [new ToolCallDelta(BlockIndex(frame), Arguments: partial)];
                    var chunk = new StreamChunk(ReadText(delta["text"]), ToolCalls: tools,
                        ReasoningDelta: ReadText(delta["thinking"]),
                        ReasoningSignature: ReadText(delta["signature"]));
                    return chunk == default ? [] : [chunk];
                }
                case "message_delta":
                    _finish = ReadText(frame["delta"]?["stop_reason"]) ?? _finish;
                    ReadMessageUsage(frame["usage"]);
                    return [];
                case "message_stop":
                    if (string.IsNullOrEmpty(_finish))
                        throw new InvalidDataException("Magpie 上游流缺少完成原因。");
                    Done = true;
                    return [new StreamChunk(null, _finish, Usage())];
                default:
                    return [];
            }
        }

        private IReadOnlyList<StreamChunk?> ReadResponses(JsonObject frame, string? eventName)
        {
            var type = ReadText(frame["type"]) ?? eventName;
            switch (type)
            {
                case "response.output_text.delta":
                {
                    _responseTextEmitted = true;
                    var delta = ReadText(frame["delta"]);
                    return string.IsNullOrEmpty(delta) ? [] : [new StreamChunk(delta)];
                }
                case "response.refusal.delta":
                {
                    _responseTextEmitted = true;
                    var delta = ReadText(frame["delta"]);
                    return string.IsNullOrEmpty(delta) ? [] : [new StreamChunk(delta)];
                }
                case "response.reasoning_summary_text.delta":
                case "response.reasoning_text.delta":
                case "response.reasoning_summary.delta":
                {
                    _responseReasoningEmitted = true;
                    var delta = ReadText(frame["delta"]);
                    return string.IsNullOrEmpty(delta) ? [] : [new StreamChunk(null, ReasoningDelta: delta)];
                }
                case "response.output_item.added":
                    return AddResponseTool(frame);
                case "response.function_call_arguments.delta":
                case "response.custom_tool_call_input.delta":
                    return AppendResponseToolArguments(frame, ReadText(frame["delta"]));
                case "response.function_call_arguments.done":
                case "response.custom_tool_call_input.done":
                    return FinishResponseToolArguments(frame,
                        ReadText(frame["arguments"]) ?? ReadText(frame["input"]));
                case "response.output_item.done":
                    return FinishResponseTool(frame);
                case "response.completed":
                case "response.incomplete":
                case "response.cancelled":
                case "response.failed":
                    return CompleteResponses(frame, type);
                default:
                    return [];
            }
        }

        private IReadOnlyList<StreamChunk?> AddResponseTool(JsonObject frame)
        {
            if (frame["item"] is not JsonObject item
                || ReadText(item["type"]) is not ("function_call" or "custom_tool_call"))
                return [];
            var state = ResponseTool(frame, item);
            if (state is null) return [];
            state.Id ??= ReadText(item["call_id"]) ?? ReadText(item["id"]);
            state.Name ??= ReadText(item["name"]);
            var initial = ReadArguments(item["arguments"] ?? item["input"]);
            if (string.IsNullOrEmpty(state.Name)) return [];
            state.Started = true;
            state.EmittedArguments = !string.IsNullOrEmpty(initial);
            return [new StreamChunk(null, ToolCalls:
                [new ToolCallDelta(state.Index, state.Id, "function", state.Name, initial)])];
        }

        private IReadOnlyList<StreamChunk?> AppendResponseToolArguments(JsonObject frame, string? delta)
        {
            if (string.IsNullOrEmpty(delta)) return [];
            var state = ResponseTool(frame, null);
            if (state is null || !state.Started) return [];
            state.EmittedArguments = true;
            return [new StreamChunk(null, ToolCalls:
                [new ToolCallDelta(state.Index, Arguments: delta)])];
        }

        private IReadOnlyList<StreamChunk?> FinishResponseToolArguments(JsonObject frame, string? arguments)
        {
            var state = ResponseTool(frame, null);
            if (state is null || state.EmittedArguments || string.IsNullOrEmpty(arguments)
                || string.IsNullOrEmpty(state.Name))
                return [];
            state.Started = true;
            state.EmittedArguments = true;
            return [new StreamChunk(null, ToolCalls:
                [new ToolCallDelta(state.Index, state.Id, "function", state.Name, arguments)])];
        }

        private IReadOnlyList<StreamChunk?> FinishResponseTool(JsonObject frame)
        {
            if (frame["item"] is not JsonObject item
                || ReadText(item["type"]) is not ("function_call" or "custom_tool_call"))
                return [];
            var state = ResponseTool(frame, item);
            if (state is null) return [];
            state.Id ??= ReadText(item["call_id"]) ?? ReadText(item["id"]);
            state.Name ??= ReadText(item["name"]);
            var arguments = ReadArguments(item["arguments"] ?? item["input"]);
            if (state.Started)
            {
                if (state.EmittedArguments || string.IsNullOrEmpty(arguments)) return [];
                state.EmittedArguments = true;
                return [new StreamChunk(null, ToolCalls:
                    [new ToolCallDelta(state.Index, Arguments: arguments)])];
            }
            if (string.IsNullOrEmpty(state.Name)) return [];
            state.Started = true;
            state.EmittedArguments = !string.IsNullOrEmpty(arguments);
            return [new StreamChunk(null, ToolCalls:
                [new ToolCallDelta(state.Index, state.Id, "function", state.Name, arguments)])];
        }

        private List<StreamChunk?> CompleteResponses(JsonObject frame, string type)
        {
            var response = frame["response"] as JsonObject ?? [];
            var result = new List<StreamChunk?>();
            if (type == "response.failed" || type == "response.cancelled")
            {
                Done = true;
                result.Add(ErrorChunk(ParseError(frame.ToJsonString()), "upstream_stream_error"));
                return result;
            }

            if (!_responseTextEmitted && response["output"] is JsonArray { Count: > 0 } output)
            {
                var text = new StringBuilder();
                foreach (var item in output.OfType<JsonObject>())
                {
                    if (ReadText(item["type"]) != "message") continue;
                    foreach (var part in item["content"] as JsonArray ?? [])
                        if (part is JsonObject block)
                            text.Append(JoinText(ReadText(block["text"]), ReadText(block["refusal"])));
                }
                if (text.Length > 0) result.Add(new StreamChunk(text.ToString()));
            }
            if (!_responseReasoningEmitted && response["output"] is JsonArray { Count: > 0 } outputForReasoning)
            {
                var reasoning = new StringBuilder();
                foreach (var item in outputForReasoning.OfType<JsonObject>())
                {
                    if (ReadText(item["type"]) != "reasoning") continue;
                    foreach (var part in item["summary"] as JsonArray ?? [])
                        if (part is JsonObject block) reasoning.Append(ReadText(block["text"]));
                }
                if (reasoning.Length > 0)
                    result.Add(new StreamChunk(null, ReasoningDelta: reasoning.ToString()));
            }

            foreach (var item in response["output"] as JsonArray ?? [])
            {
                if (item is not JsonObject outputItem || ReadText(outputItem["type"]) is not ("function_call" or "custom_tool_call")
                    || (outputItem["call_id"]?.GetValue<string>() is not { } callId || _responseTools.Values.Any(tool => tool.Id == callId)))
                    continue;
                result.AddRange(FinishResponseTool(new JsonObject { ["item"] = outputItem.DeepClone() }));
            }
            if (_responseTools.Values.Any(tool => string.IsNullOrWhiteSpace(tool.Name)))
                throw new InvalidDataException("Magpie 工具调用缺少名称。");

            var reason = type == "response.incomplete"
                ? response["incomplete_details"]?["reason"]?.GetValue<string>()
                : null;
            Done = true;
            result.Add(new StreamChunk(
                null,
                reason switch
                {
                    "max_output_tokens" => "length",
                    "content_filter" => "content_filter",
                    _ => "stop"
                },
                ReadUsage(response["usage"])));
            return result;
        }

        private ResponsesToolState? ResponseTool(JsonObject frame, JsonObject? item)
        {
            var outputIndex = ReadInt(frame["output_index"])
                ?? ReadInt(item?["output_index"])
                ?? _responseTools.Count;
            var itemId = ReadText(frame["item_id"]) ?? ReadText(item?["id"]);
            if (itemId is not null
                && _responseTools.Values.FirstOrDefault(tool => tool.ItemId == itemId) is { } known)
                return known;
            if (_responseTools.TryGetValue(outputIndex, out var existing))
                return existing;
            if (item is null && frame["item_id"] is null && frame["output_index"] is null)
                return null;
            var created = new ResponsesToolState(outputIndex, itemId);
            _responseTools[outputIndex] = created;
            return created;
        }

        private Usage? Usage()
        {
            if (_inputTokens is not int input || _outputTokens is not int output) return null;
            return new Usage(input, output, input + output);
        }

        private void ReadMessageUsage(JsonNode? node)
        {
            if (node is not JsonObject usage) return;
            _inputTokens = ReadInt(usage["input_tokens"]) ?? _inputTokens;
            _outputTokens = ReadInt(usage["output_tokens"]) ?? _outputTokens;
        }

        private void ValidateChatTools()
        {
            if (_chatTools.Values.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("Magpie 工具调用缺少名称。");
        }

        private static int BlockIndex(JsonObject frame)
            => ReadInt(frame["index"])
                ?? throw new InvalidDataException("Magpie 内容块缺少索引。");
    }

    private static ToolCallDelta[]? ReadChatTools(JsonArray? tools)
    {
        if (tools is not { Count: > 0 }) return null;
        var result = new List<ToolCallDelta>(tools.Count);
        var fallback = 0;
        foreach (var item in tools)
        {
            if (item is not JsonObject tool)
                throw new InvalidDataException("Magpie 工具调用格式无效。");
            var function = tool["function"] as JsonObject;
            result.Add(new ToolCallDelta(
                ReadInt(tool["index"]) ?? fallback++,
                ReadText(tool["id"]),
                ReadText(tool["type"]) ?? "function",
                ReadText(function?["name"]),
                ReadArguments(function?["arguments"])));
        }
        return result.ToArray();
    }

    private sealed class ToolAccumulator
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public StringBuilder Arguments { get; } = new();
    }

    private sealed class ResponsesToolState(int index, string? itemId)
    {
        public int Index { get; } = index;
        public string? ItemId { get; } = itemId;
        public string? Id { get; set; }
        public string? Name { get; set; }
        public bool Started { get; set; }
        public bool EmittedArguments { get; set; }
    }
}
