using System.Text;
using System.Text.Json.Nodes;
using Router.Contracts.Domain;
using Router.Infrastructure.Services;

namespace Router.Host.Plugins.Magpie;

/// <summary>将仅支持 SSE 的上游回复交给宿主现有的非流式协议写入器。</summary>
internal sealed class MagpieCompletion
{
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _reasoning = new();
    private readonly StringBuilder _signature = new();
    private readonly SortedDictionary<int, ToolCallAccumulator> _calls = new();
    private string? _finish;
    private int? _inputTokens;
    private int? _outputTokens;

    internal static async Task<AdapterCompletion> ReadAsync(Stream stream, AdapterRequest request, TimeSpan idle, CancellationToken token)
    {
        var messages = request.Endpoint == "/v1/messages";
        var result = new MagpieCompletion();
        var remainingBytes = 32 << 20;
        await foreach (var item in SseFrameReader.ReadAsync(stream, idleTimeout: idle, cancellationToken: token))
        {
            if (item.Event == "error") throw new InvalidDataException("Magpie 上游返回了流式错误事件。");
            remainingBytes -= Encoding.UTF8.GetByteCount(item.Data);
            if (remainingBytes < 0) throw new InvalidDataException("Magpie 非流式响应超过 32 MiB 聚合上限。");
            if (string.IsNullOrWhiteSpace(item.Data)) continue;
            if (!messages && item.Data == "[DONE]") return result.Complete(request.Model);
            if (JsonNode.Parse(item.Data) is not JsonObject frame || frame["error"] is not null || frame["type"]?.ToString() == "error")
                throw new InvalidDataException("Magpie 上游返回了流式错误事件。");
            if (messages && frame["type"]?.ToString() == "message_stop") return result.Complete(request.Model);
            if (messages) result.ReadMessage(frame);
            else result.ReadChat(frame);
        }
        throw new InvalidDataException("Magpie 上游流提前结束，未收到结束标记。");
    }

    private void ReadChat(JsonObject frame)
    {
        if (frame["usage"] is JsonObject usage)
        {
            _inputTokens = usage["prompt_tokens"]?.GetValue<int>() ?? _inputTokens;
            _outputTokens = usage["completion_tokens"]?.GetValue<int>() ?? _outputTokens;
        }
        if (frame["choices"] is not JsonArray { Count: > 0 } choices) return;
        if (choices.Count != 1 || choices[0]?["index"]?.GetValue<int>() > 0)
            throw new InvalidDataException("Magpie 非流式聚合仅支持单个候选回复。");
        var choice = choices[0] ?? throw new InvalidDataException("Magpie 上游返回了空候选回复。");
        if (choice["finish_reason"]?.ToString() is { Length: > 0 } finish) _finish = finish;
        if (choice["delta"] is not JsonObject delta) return;
        _text.Append(delta["content"]?.GetValue<string>());
        var reasoning = delta["reasoning_content"]?.GetValue<string>();
        _reasoning.Append(string.IsNullOrEmpty(reasoning) ? delta["reasoning"]?.GetValue<string>() : reasoning);
        _signature.Append(delta["reasoning_signature"]?.GetValue<string>());
        if (delta["tool_calls"] is not JsonArray tools) return;
        foreach (var item in tools)
        {
            if (item is not JsonObject tool) throw new InvalidDataException("Magpie 工具调用格式无效。");
            var function = tool["function"];
            ApplyTool(new(tool["index"]?.GetValue<int>() ?? 0, tool["id"]?.ToString(), "function",
                function?["name"]?.ToString(), function?["arguments"]?.GetValue<string>()));
        }
    }

    private void ReadMessage(JsonObject frame)
    {
        var delta = frame["delta"];
        switch (frame["type"]?.ToString())
        {
            case "message_start":
                _inputTokens = frame["message"]?["usage"]?["input_tokens"]?.GetValue<int>();
                break;
            case "content_block_start" when frame["content_block"] is JsonObject block:
                _text.Append(block["text"]?.GetValue<string>());
                _reasoning.Append(block["thinking"]?.GetValue<string>());
                if (block["type"]?.ToString() == "tool_use")
                {
                    var input = block["input"] is JsonObject { Count: > 0 } initial ? initial.ToJsonString() : null;
                    ApplyTool(new(BlockIndex(frame), block["id"]?.ToString(), "function", block["name"]?.ToString(), input));
                }
                break;
            case "content_block_delta":
                _text.Append(delta?["text"]?.GetValue<string>());
                _reasoning.Append(delta?["thinking"]?.GetValue<string>());
                _signature.Append(delta?["signature"]?.GetValue<string>());
                if (delta?["partial_json"]?.GetValue<string>() is { } args)
                    ApplyTool(new(BlockIndex(frame), Arguments: args));
                break;
            case "message_delta":
                _finish = delta?["stop_reason"]?.ToString() ?? _finish;
                _outputTokens = frame["usage"]?["output_tokens"]?.GetValue<int>() ?? _outputTokens;
                break;
        }
    }

    private static int BlockIndex(JsonObject frame) => frame["index"]?.GetValue<int>()
        ?? throw new InvalidDataException("Magpie 工具调用缺少内容块索引。");

    private void ApplyTool(ToolCallDelta delta)
    {
        if (!_calls.TryGetValue(delta.Index, out var call))
        {
            call = new ToolCallAccumulator();
            _calls.Add(delta.Index, call);
        }
        call.Apply(delta);
    }

    private AdapterCompletion Complete(string model)
    {
        if (string.IsNullOrEmpty(_finish)) throw new InvalidDataException("Magpie 上游流缺少完成原因。");
        var tools = new List<AdapterToolCall>();
        foreach (var (index, call) in _calls)
        {
            if (string.IsNullOrEmpty(call.Name)) throw new InvalidDataException("Magpie 工具调用缺少名称。");
            var args = call.Arguments;
            if (args.Length == 0 && _finish == "tool_use") args = "{}";
            tools.Add(new AdapterToolCall(index, call.Id, call.Name, args));
        }
        var usage = _inputTokens is int input && _outputTokens is int output ? new Usage(input, output, input + output) : null;
        return new AdapterCompletion(model, _text.ToString(), _finish, usage, tools,
            _reasoning.Length == 0 ? null : _reasoning.ToString(), _signature.Length == 0 ? null : _signature.ToString());
    }
}
