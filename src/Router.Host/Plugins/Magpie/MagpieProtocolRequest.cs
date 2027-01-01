using System.Text.Json;
using System.Text.Json.Nodes;
using Router.Contracts.Domain;

namespace Router.Host.Plugins.Magpie;

/// <summary>将宿主的统一请求转换为 Magpie 模型声明的原生文本协议。</summary>
internal static class MagpieProtocolRequest
{
    private const int DefaultAnthropicMaxTokens = 4096;

    public static JsonObject Build(
        AdapterRequest request,
        string upstreamModel,
        string targetEndpoint,
        bool stream,
        int outputLimit)
    {
        if (request.Endpoint == "/v1/responses" && targetEndpoint != "/v1/responses")
            RejectStatefulResponses(request);
        if (request.Endpoint == "/v1/messages" && targetEndpoint != "/v1/messages")
            RejectAnthropicThinkingHistory(request);
        if (targetEndpoint == "/v1/messages"
            && (Extension(request, "response_format") is not null || Extension(request, "text") is not null))
            throw new NotSupportedException(
                "Anthropic Messages 跨协议转换暂不支持 response_format/text.format。");
        if ((targetEndpoint is "/v1/responses" or "/v1/messages") && HasHistoricalReasoning(request))
            throw new NotSupportedException(
                $"跨协议转换到 {targetEndpoint} 暂不支持保留历史 reasoning_content/reasoning。");

        return targetEndpoint switch
        {
            "/v1/chat/completions" => BuildChat(request, upstreamModel, stream),
            "/v1/responses" => BuildResponses(request, upstreamModel, stream),
            "/v1/messages" => BuildMessages(request, upstreamModel, stream, outputLimit),
            _ => throw new NotSupportedException($"Magpie 不支持将文本请求转换为 {targetEndpoint}。")
        };
    }

    private static void RejectStatefulResponses(AdapterRequest request)
    {
        foreach (var name in new[] { "previous_response_id", "conversation", "prompt" })
            if (Extension(request, name) is not null)
                throw new NotSupportedException(
                    $"Responses 参数 {name} 依赖平台侧会话状态，跨协议转换无法保留完整上下文。");
        if (Extension(request, "background") is JsonValue background
            && background.TryGetValue<bool>(out var enabled) && enabled)
            throw new NotSupportedException(
                "Responses 参数 background 不支持跨协议转换。");

        if (request.OriginalBody is not { ValueKind: JsonValueKind.Object } body
            || !body.TryGetProperty("input", out var input)
            || input.ValueKind != JsonValueKind.Array)
            return;
        foreach (var item in input.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("type", out var typeNode)
                || typeNode.ValueKind != JsonValueKind.String)
                continue;
            var type = typeNode.GetString()?.ToLowerInvariant();
            if (type is null or "message" or "function_call" or "custom_tool_call"
                or "function_call_output" or "custom_tool_call_output")
                continue;
            if (type == "item_reference")
                throw new NotSupportedException(
                    "Responses input 中的 item_reference 依赖平台侧历史，跨协议转换无法保留完整上下文。");
            throw new NotSupportedException(
                $"Responses input 项 {type} 暂不支持跨协议转换。");
        }
    }

    private static void RejectAnthropicThinkingHistory(AdapterRequest request)
    {
        if (request.OriginalBody is not { ValueKind: JsonValueKind.Object } body
            || !body.TryGetProperty("messages", out var messages)
            || messages.ValueKind != JsonValueKind.Array)
            return;
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object
                || !message.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object
                    || !block.TryGetProperty("type", out var type)
                    || type.ValueKind != JsonValueKind.String)
                    continue;
                if (type.GetString() is not ("thinking" or "redacted_thinking")) continue;
                throw new NotSupportedException(
                    $"Anthropic 历史 {type.GetString()} 内容块依赖签名，跨协议转换无法保留完整上下文。");
            }
        }
    }

    private static JsonObject BuildChat(AdapterRequest request, string upstreamModel, bool stream)
    {
        var messages = new JsonArray();
        foreach (var message in request.Messages)
        {
            var role = message.Role.ToLowerInvariant();
            switch (role)
            {
                case "system":
                case "developer":
                    AddRequiredText(messages, "system", message);
                    break;
                case "user":
                    AddChatMessage(messages, "user", message);
                    break;
                case "assistant":
                    AddChatAssistant(messages, message);
                    break;
                case "tool":
                case "function":
                    AddChatToolResult(messages, message);
                    break;
                default:
                    throw new NotSupportedException($"Chat Completions 不支持角色 {message.Role}。");
            }
        }

        var body = new JsonObject
        {
            ["model"] = upstreamModel,
            ["stream"] = stream,
            ["messages"] = messages
        };
        CopySampling(body, request, "stop");
        if (request.MaxTokens is { } maxTokens) body["max_tokens"] = maxTokens;
        CopyReasoningEffort(body, request);
        CopyChatResponseFormat(body, request);
        AddChatTools(body, request);
        return body;
    }

    private static JsonObject BuildResponses(AdapterRequest request, string upstreamModel, bool stream)
    {
        var input = new JsonArray();
        var instructions = new List<string>();
        foreach (var message in request.Messages)
        {
            var role = message.Role.ToLowerInvariant();
            switch (role)
            {
                case "system":
                case "developer":
                    instructions.Add(RequiredText(message, "Responses instructions"));
                    break;
                case "user":
                    input.Add(ResponsesMessage("user", message));
                    break;
                case "assistant":
                    AddResponsesAssistant(input, message);
                    break;
                case "tool":
                case "function":
                    input.Add(ResponsesToolResult(message));
                    break;
                default:
                    throw new NotSupportedException($"Responses 不支持角色 {message.Role}。");
            }
        }

        var body = new JsonObject
        {
            ["model"] = upstreamModel,
            ["stream"] = stream,
            ["input"] = input
        };
        if (Extension(request, "stop") is not null || Extension(request, "stop_sequences") is not null)
            throw new NotSupportedException("Responses 跨协议转换不支持 stop/stop_sequences。");
        if (instructions.Count > 0) body["instructions"] = string.Join("\n\n", instructions);
        CopySampling(body, request, null);
        if (request.MaxTokens is { } maxTokens) body["max_output_tokens"] = maxTokens;
        CopyResponsesReasoning(body, request);
        CopyResponsesTextFormat(body, request);
        AddResponsesTools(body, request);
        return body;
    }

    private static JsonObject BuildMessages(
        AdapterRequest request,
        string upstreamModel,
        bool stream,
        int outputLimit)
    {
        var messages = new JsonArray();
        var system = new List<string>();
        foreach (var message in request.Messages)
        {
            var role = message.Role.ToLowerInvariant();
            switch (role)
            {
                case "system":
                case "developer":
                    system.Add(RequiredText(message, "Anthropic system"));
                    break;
                case "user":
                    AddAnthropicMessage(messages, "user", AnthropicUserContent(message));
                    break;
                case "assistant":
                    AddAnthropicAssistant(messages, message);
                    break;
                case "tool":
                case "function":
                    AddAnthropicToolResult(messages, message);
                    break;
                default:
                    throw new NotSupportedException($"Anthropic Messages 不支持角色 {message.Role}。");
            }
        }

        var body = new JsonObject
        {
            ["model"] = upstreamModel,
            ["stream"] = stream,
            ["messages"] = messages,
            ["max_tokens"] = request.MaxTokens
                ?? (outputLimit > 0 ? outputLimit : DefaultAnthropicMaxTokens)
        };
        if (system.Count > 0) body["system"] = string.Join("\n\n", system);
        CopySampling(body, request, "stop_sequences");
        CopyAnthropicReasoning(body, request);
        AddAnthropicTools(body, request);
        return body;
    }

    private static void AddRequiredText(JsonArray messages, string role, AdapterMessage message)
    {
        var text = RequiredText(message, role);
        messages.Add(new JsonObject { ["role"] = role, ["content"] = text });
    }

    private static string RequiredText(AdapterMessage message, string target)
    {
        if (message.ContentParts is { Count: > 0 } parts
            && parts.Any(part => part.Kind != AdapterContentPartKind.Text))
            throw new NotSupportedException($"{target} 的 system 内容不支持图片或文件。");
        return message.Content;
    }

    private static void AddChatMessage(JsonArray messages, string role, AdapterMessage message)
    {
        var content = message.ContentParts is { Count: > 0 }
            ? AdapterContentFormatter.ToChatContent(message)
            : message.Content;
        messages.Add(new JsonObject
        {
            ["role"] = role,
            ["content"] = JsonSerializer.SerializeToNode(content)
        });
    }

    private static void AddChatAssistant(JsonArray messages, AdapterMessage message)
    {
        var calls = ReadToolCalls(message);
        if (string.IsNullOrEmpty(message.Content) && message.ContentParts is not { Count: > 0 } && calls.Count == 0)
            return;

        var item = new JsonObject { ["role"] = "assistant" };
        if (message.ContentParts is { Count: > 0 })
            item["content"] = JsonSerializer.SerializeToNode(AdapterContentFormatter.ToChatContent(message));
        else if (!string.IsNullOrEmpty(message.Content))
            item["content"] = message.Content;
        else
            item["content"] = null;

        if (ReasoningContent(message) is { } reasoning) item["reasoning_content"] = reasoning;
        if (!string.IsNullOrWhiteSpace(message.Name)) item["name"] = message.Name;
        if (calls.Count > 0)
        {
            var toolCalls = new JsonArray();
            var fallbackIndex = 0;
            foreach (var call in calls)
                toolCalls.Add(ChatToolCall(call, fallbackIndex++));
            item["tool_calls"] = toolCalls;
        }
        messages.Add(item);
    }

    private static void AddChatToolResult(JsonArray messages, AdapterMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.ToolCallId))
            throw new NotSupportedException("Chat Completions 工具结果缺少 tool_call_id。");
        var content = message.ContentParts is { Count: > 0 }
            ? AdapterContentFormatter.ToChatContent(message)
            : message.Content;
        var item = new JsonObject
        {
            ["role"] = "tool",
            ["tool_call_id"] = message.ToolCallId,
            ["content"] = JsonSerializer.SerializeToNode(content)
        };
        if (!string.IsNullOrWhiteSpace(message.Name)) item["name"] = message.Name;
        messages.Add(item);
    }

    private static void AddChatTools(JsonObject body, AdapterRequest request)
    {
        if (request.Tools.Count == 0) return;
        var tools = new JsonArray();
        foreach (var raw in request.Tools)
        {
            var tool = NormalizeTool(raw);
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = FunctionSchema(tool)
            });
        }
        body["tools"] = tools;
        AddOpenAiToolOptions(body, request, nested: true);
    }

    private static void AddResponsesTools(JsonObject body, AdapterRequest request)
    {
        if (request.Tools.Count == 0) return;
        var tools = new JsonArray();
        foreach (var raw in request.Tools)
        {
            var tool = NormalizeTool(raw);
            var schema = FunctionSchema(tool);
            schema["type"] = "function";
            tools.Add(schema);
        }
        body["tools"] = tools;
        AddOpenAiToolOptions(body, request, nested: false);
    }

    private static void AddAnthropicTools(JsonObject body, AdapterRequest request)
    {
        if (request.Tools.Count == 0) return;
        var choice = ToolChoice(request);
        var parallel = ParallelToolCalls(request);
        var tools = new JsonArray();
        foreach (var raw in request.Tools)
        {
            var tool = NormalizeTool(raw);
            var item = new JsonObject { ["name"] = RequiredString(tool, "name", "工具定义") };
            if (tool["description"] is { } description) item["description"] = description.DeepClone();
            item["input_schema"] = tool["parameters"]?.DeepClone()
                ?? tool["input_schema"]?.DeepClone()
                ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
            tools.Add(item);
        }
        body["tools"] = tools;

        JsonNode? mappedChoice = choice switch
        {
            null => parallel == false ? new JsonObject { ["type"] = "auto" } : null,
            JsonValue value when value.TryGetValue<string>(out var text) => text switch
            {
                "auto" => new JsonObject { ["type"] = "auto" },
                "none" => new JsonObject { ["type"] = "none" },
                "required" or "any" => new JsonObject { ["type"] = "any" },
                _ => throw new NotSupportedException($"Anthropic 不支持工具选择方式 {text}。")
            },
            JsonObject selected => MapAnthropicToolChoice(selected),
            _ => throw new NotSupportedException("Anthropic 不支持当前 tool_choice 格式。")
        };
        if (mappedChoice is JsonObject mapped && parallel == false)
            mapped["disable_parallel_tool_use"] = true;
        if (mappedChoice is not null) body["tool_choice"] = mappedChoice;
    }

    private static JsonObject? MapAnthropicToolChoice(JsonObject selected)
    {
        var type = selected["type"]?.GetValue<string>();
        if (type is "auto" or "none" or "any")
            return new JsonObject { ["type"] = type };
        if (type == "tool")
        {
            var name = selected["name"]?.GetValue<string>()
                ?? selected["function"]?["name"]?.GetValue<string>();
            return new JsonObject
            {
                ["type"] = "tool",
                ["name"] = name ?? throw new NotSupportedException("tool_choice 缺少工具名称。")
            };
        }
        if (type == "function" || selected["function"] is JsonObject)
        {
            var name = selected["function"]?["name"]?.GetValue<string>()
                ?? selected["name"]?.GetValue<string>();
            return new JsonObject
            {
                ["type"] = "tool",
                ["name"] = name ?? throw new NotSupportedException("tool_choice 缺少工具名称。")
            };
        }
        throw new NotSupportedException($"Anthropic 不支持工具选择类型 {type ?? "(missing)"}。");
    }

    private static void AddOpenAiToolOptions(JsonObject body, AdapterRequest request, bool nested)
    {
        var choice = ToolChoice(request);
        if (choice is not null)
        {
            body["tool_choice"] = choice switch
            {
                JsonObject selected => MapOpenAiToolChoice(selected, nested),
                _ => choice.DeepClone()
            };
        }
        if (ParallelToolCalls(request) is { } parallel) body["parallel_tool_calls"] = parallel;
    }

    private static JsonNode MapOpenAiToolChoice(JsonObject selected, bool nested)
    {
        var type = selected["type"]?.GetValue<string>();
        if (type == "any") return JsonValue.Create("required");
        if (type == "tool")
        {
            var name = selected["name"]?.GetValue<string>()
                ?? throw new NotSupportedException("tool_choice 缺少工具名称。");
            return nested
                ? new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = name }
                }
                : new JsonObject { ["type"] = "function", ["name"] = name };
        }
        if (type == "function" || selected["function"] is JsonObject)
        {
            if (nested && selected["function"] is JsonObject) return selected.DeepClone();
            var name = selected["function"]?["name"]?.GetValue<string>()
                ?? selected["name"]?.GetValue<string>()
                ?? throw new NotSupportedException("tool_choice 缺少工具名称。");
            return nested
                ? new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = name }
                }
                : new JsonObject { ["type"] = "function", ["name"] = name };
        }
        if (type is "auto" or "none" or "required")
            return JsonValue.Create(type)!;
        throw new NotSupportedException($"目标协议不支持工具选择类型 {type ?? "(missing)"}。");
    }

    private static JsonObject NormalizeTool(object raw)
    {
        if (ToNode(raw) is not JsonObject source)
            throw new NotSupportedException("Magpie 工具定义必须是 JSON 对象。");
        var type = source["type"]?.GetValue<string>();
        if (type is not null and not "function")
            throw new NotSupportedException($"暂不支持将 {type} 工具跨协议转换。");
        var function = source["function"] as JsonObject ?? source;
        var name = function["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name))
            throw new NotSupportedException("工具定义缺少 name。");

        var result = new JsonObject { ["name"] = name };
        if (function["description"] is { } description) result["description"] = description.DeepClone();
        if (function["parameters"] is { } parameters) result["parameters"] = parameters.DeepClone();
        else if (function["input_schema"] is { } inputSchema) result["parameters"] = inputSchema.DeepClone();
        if (function["strict"] is { } strict) result["strict"] = strict.DeepClone();
        return result;
    }

    private static JsonObject FunctionSchema(JsonObject tool)
    {
        var schema = new JsonObject { ["name"] = tool["name"]!.GetValue<string>() };
        if (tool["description"] is { } description) schema["description"] = description.DeepClone();
        schema["parameters"] = tool["parameters"]?.DeepClone()
            ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
        if (tool["strict"] is { } strict) schema["strict"] = strict.DeepClone();
        return schema;
    }

    private static void AddAnthropicAssistant(JsonArray messages, AdapterMessage message)
    {
        var blocks = new JsonArray();
        var content = message.ContentParts is { Count: > 0 }
            ? AdapterContentFormatter.ToAnthropicContent(message)
            : string.IsNullOrEmpty(message.Content) ? [] : AdapterContentFormatter.ToAnthropicContent(message);
        foreach (var block in content) blocks.Add(JsonSerializer.SerializeToNode(block));

        var index = 0;
        foreach (var call in ReadToolCalls(message))
        {
            var id = call.Id ?? $"call_{index++}";
            blocks.Add(new JsonObject
            {
                ["type"] = "tool_use",
                ["id"] = id,
                ["name"] = call.Name,
                ["input"] = ParseToolInput(call.Arguments)
            });
        }
        AddAnthropicMessage(messages, "assistant", blocks);
    }

    private static void AddAnthropicToolResult(JsonArray messages, AdapterMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.ToolCallId))
            throw new NotSupportedException("Anthropic 工具结果缺少 tool_call_id。");
        var blocks = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "tool_result",
                ["tool_use_id"] = message.ToolCallId,
                ["content"] = AnthropicToolResultContent(message)
            }
        };
        AddAnthropicMessage(messages, "user", blocks);
    }

    private static JsonNode AnthropicToolResultContent(AdapterMessage message)
    {
        if (message.ContentParts is not { Count: > 0 })
            return JsonValue.Create(message.Content)!;
        var blocks = AdapterContentFormatter.ToAnthropicContent(message);
        return JsonSerializer.SerializeToNode(blocks)!;
    }

    private static JsonArray AnthropicUserContent(AdapterMessage message)
        => JsonSerializer.SerializeToNode(AdapterContentFormatter.ToAnthropicContent(message))!.AsArray();

    private static void AddAnthropicMessage(JsonArray messages, string role, JsonArray content)
    {
        if (content.Count == 0) return;
        if (messages.LastOrDefault() is JsonObject last
            && last["role"]?.GetValue<string>() == role
            && last["content"] is JsonArray existing)
        {
            foreach (var block in content) existing.Add(block);
            return;
        }
        messages.Add(new JsonObject { ["role"] = role, ["content"] = content });
    }

    private static JsonObject ResponsesMessage(string role, AdapterMessage message)
        => new()
        {
            ["role"] = role,
            ["content"] = JsonSerializer.SerializeToNode(
                AdapterContentFormatter.ToResponsesContent(message, isAssistant: role == "assistant"))
        };

    private static void AddResponsesAssistant(JsonArray input, AdapterMessage message)
    {
        if (!string.IsNullOrEmpty(message.Content) || message.ContentParts is { Count: > 0 })
            input.Add(ResponsesMessage("assistant", message));
        var index = 0;
        foreach (var call in ReadToolCalls(message))
        {
            input.Add(new JsonObject
            {
                ["type"] = "function_call",
                ["call_id"] = call.Id ?? $"call_{index++}",
                ["name"] = call.Name,
                ["arguments"] = call.Arguments ?? "{}"
            });
        }
    }

    private static JsonObject ResponsesToolResult(AdapterMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.ToolCallId))
            throw new NotSupportedException("Responses 工具结果缺少 call_id。");
        JsonNode output = message.ContentParts is { Count: > 0 }
            ? JsonSerializer.SerializeToNode(AdapterContentFormatter.ToResponsesContent(message, isAssistant: false))!
            : JsonValue.Create(message.Content)!;
        return new JsonObject
        {
            ["type"] = "function_call_output",
            ["call_id"] = message.ToolCallId,
            ["output"] = output
        };
    }

    private static void CopySampling(JsonObject body, AdapterRequest request, string? stopName)
    {
        if (request.Temperature is { } temperature) body["temperature"] = temperature;
        if (Extension(request, "top_p") is { } topP) body["top_p"] = topP;
        if (stopName is null) return;
        var stop = Extension(request, stopName)
            ?? Extension(request, stopName == "stop" ? "stop_sequences" : "stop");
        if (stop is null) return;
        if (stopName == "stop_sequences")
        {
            body[stopName] = stop is JsonArray ? stop.DeepClone()
                : new JsonArray(stop.DeepClone());
        }
        else
        {
            body[stopName] = stop.DeepClone();
        }
    }

    private static void CopyReasoningEffort(JsonObject body, AdapterRequest request)
    {
        if (Extension(request, "reasoning_effort") is { } effort) body["reasoning_effort"] = effort.DeepClone();
    }

    private static void CopyResponsesReasoning(JsonObject body, AdapterRequest request)
    {
        if (Extension(request, "reasoning") is { } reasoning)
            body["reasoning"] = reasoning.DeepClone();
        else if (Extension(request, "reasoning_effort") is { } effort)
            body["reasoning"] = new JsonObject { ["effort"] = effort.DeepClone() };
    }

    private static void CopyChatResponseFormat(JsonObject body, AdapterRequest request)
    {
        if (Extension(request, "response_format") is { } chatFormat)
        {
            body["response_format"] = chatFormat.DeepClone();
            return;
        }
        if (Extension(request, "text") is not JsonObject text) return;
        if (text["verbosity"] is not null)
            throw new NotSupportedException("Chat Completions 不支持 Responses text.verbosity。");
        if (text["format"] is not { } format) return;
        if (ResponsesFormatToChat(format) is { } converted) body["response_format"] = converted;
    }

    private static JsonObject? ResponsesFormatToChat(JsonNode format)
    {
        if (format is not JsonObject source || source["type"]?.GetValue<string>() is not { } type)
            throw new NotSupportedException("Responses text.format 格式无效。");
        if (type == "text") return null;
        if (type == "json_object") return new JsonObject { ["type"] = "json_object" };
        if (type != "json_schema")
            throw new NotSupportedException($"Chat Completions 不支持 Responses text.format 类型 {type}。");

        var schema = new JsonObject
        {
            ["name"] = RequiredString(source, "name", "Responses text.format "),
            ["schema"] = source["schema"]?.DeepClone()
                ?? throw new NotSupportedException("Responses text.format 缺少 schema。")
        };
        if (source["description"] is { } description) schema["description"] = description.DeepClone();
        if (source["strict"] is { } strict) schema["strict"] = strict.DeepClone();
        return new JsonObject { ["type"] = "json_schema", ["json_schema"] = schema };
    }

    private static void CopyResponsesTextFormat(JsonObject body, AdapterRequest request)
    {
        if (Extension(request, "text") is { } text)
        {
            body["text"] = text.DeepClone();
            return;
        }
        if (Extension(request, "response_format") is not JsonObject format) return;
        body["text"] = new JsonObject { ["format"] = ChatFormatToResponses(format) };
    }

    private static JsonObject ChatFormatToResponses(JsonObject format)
    {
        if (format["type"]?.GetValue<string>() is not { } type)
            throw new NotSupportedException("Chat response_format 缺少 type。");
        if (type is "text" or "json_object") return new JsonObject { ["type"] = type };
        if (type != "json_schema")
            throw new NotSupportedException($"Responses 不支持 Chat response_format 类型 {type}。");

        var nested = format["json_schema"] as JsonObject
            ?? throw new NotSupportedException("Chat response_format 缺少 json_schema。");
        var converted = new JsonObject
        {
            ["type"] = "json_schema",
            ["name"] = RequiredString(nested, "name", "Chat response_format "),
            ["schema"] = nested["schema"]?.DeepClone()
                ?? throw new NotSupportedException("Chat response_format 缺少 schema。")
        };
        if (nested["description"] is { } description) converted["description"] = description.DeepClone();
        if (nested["strict"] is { } strict) converted["strict"] = strict.DeepClone();
        return converted;
    }

    private static JsonNode? ReasoningContent(AdapterMessage message)
    {
        if (message.ReasoningContent is { } reasoningContent)
            return JsonSerializer.SerializeToNode(reasoningContent);
        if (message.Reasoning is { } reasoning)
            return JsonSerializer.SerializeToNode(reasoning);
        return null;
    }

    private static void CopyAnthropicReasoning(JsonObject body, AdapterRequest request)
    {
        if (Extension(request, "thinking") is { } thinking) body["thinking"] = thinking.DeepClone();
        if (Extension(request, "output_config") is { } outputConfig) body["output_config"] = outputConfig.DeepClone();
    }

    private static JsonNode? Extension(AdapterRequest request, string name)
        => request.Extensions.TryGetValue(name, out var value) ? ToNode(value)?.DeepClone() : null;

    private static JsonNode? ToolChoice(AdapterRequest request)
        => Extension(request, "tool_choice");

    private static bool? ParallelToolCalls(AdapterRequest request)
    {
        if (Extension(request, "parallel_tool_calls") is JsonValue value && value.TryGetValue<bool>(out var result))
            return result;
        if (ToolChoice(request) is JsonObject choice
            && choice["disable_parallel_tool_use"] is JsonValue disabled
            && disabled.TryGetValue<bool>(out var disable)
            && disable)
            return false;
        return null;
    }

    private static bool HasHistoricalReasoning(AdapterRequest request)
        => request.Messages.Any(message => message.ReasoningContent is not null || message.Reasoning is not null);

    private static List<NormalizedToolCall> ReadToolCalls(AdapterMessage message)
    {
        var result = new List<NormalizedToolCall>();
        foreach (var raw in message.ToolCalls ?? [])
        {
            if (ToNode(raw) is not JsonObject call)
                throw new NotSupportedException("工具调用历史格式无效。");
            var function = call["function"] as JsonObject ?? call;
            var name = function["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
                throw new NotSupportedException("工具调用历史缺少函数名称。");
            var id = call["id"]?.GetValue<string>() ?? call["call_id"]?.GetValue<string>();
            var arguments = ReadArguments(function["arguments"] ?? function["input"]);
            result.Add(new NormalizedToolCall(id, name, arguments));
        }
        return result;
    }

    private static string? ReadArguments(JsonNode? arguments)
        => arguments switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            _ => arguments.ToJsonString()
        };

    private static JsonObject ParseToolInput(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return new JsonObject();
        try
        {
            return JsonNode.Parse(arguments) as JsonObject
                ?? throw new NotSupportedException("Anthropic 工具调用参数必须是 JSON 对象。");
        }
        catch (JsonException)
        {
            throw new NotSupportedException("Anthropic 工具调用参数不是有效 JSON。");
        }
    }

    private static JsonObject ChatToolCall(NormalizedToolCall call, int index)
        => new()
        {
            ["id"] = call.Id ?? $"call_{index}",
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = call.Name,
                ["arguments"] = call.Arguments ?? "{}"
            }
        };

    private static JsonNode? ToNode(object? value)
        => value switch
        {
            null => null,
            JsonNode node => node.DeepClone(),
            JsonElement element => JsonSerializer.SerializeToNode(element),
            _ => JsonSerializer.SerializeToNode(value)
        };

    private static string RequiredString(JsonObject value, string name, string label)
        => value[name]?.GetValue<string>()
            ?? throw new NotSupportedException($"{label}缺少 {name}。");

    private sealed record NormalizedToolCall(string? Id, string Name, string? Arguments);
}
