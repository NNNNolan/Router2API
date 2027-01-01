using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Router.Contracts.Domain;
using Router.Host.Api;
using Router.Host.Plugins.Magpie;

namespace Router.Tests;

[TestClass]
public sealed class MagpieProtocolBridgeTests
{
    [TestMethod]
    public void ChatRequestConvertsToAnthropicMessagesWithToolsAndHistory()
    {
        var request = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "workbuddy/claude",
            stream = false,
            max_completion_tokens = 2048,
            temperature = 0.3,
            messages = new object[]
            {
                new { role = "system", content = "遵守规则" },
                new { role = "user", content = "你好" },
                new
                {
                    role = "assistant",
                    content = "我查一下",
                    tool_calls = new[]
                    {
                        new
                        {
                            id = "call_1",
                            type = "function",
                            function = new { name = "lookup", arguments = """{"q":"x"}""" }
                        }
                    }
                },
                new { role = "tool", tool_call_id = "call_1", content = "结果" }
            },
            tools = new[]
            {
                new
                {
                    type = "function",
                    function = new
                    {
                        name = "lookup",
                        description = "查询",
                        parameters = new { type = "object", properties = new { q = new { type = "string" } } }
                    }
                }
            },
            tool_choice = new { type = "function", function = new { name = "lookup" } }
        }));

        var body = MagpieProtocolRequest.Build(request, "claude-upstream", "/v1/messages", stream: true, outputLimit: 8192);

        body["model"]!.GetValue<string>().Should().Be("claude-upstream");
        body["stream"]!.GetValue<bool>().Should().BeTrue();
        body["max_tokens"]!.GetValue<int>().Should().Be(2048);
        body["temperature"]!.GetValue<double>().Should().Be(0.3);
        body["system"]!.GetValue<string>().Should().Be("遵守规则");
        body["tool_choice"]!["type"]!.GetValue<string>().Should().Be("tool");
        body["tool_choice"]!["name"]!.GetValue<string>().Should().Be("lookup");
        var tools = body["tools"]!.AsArray();
        tools.Should().ContainSingle();
        tools[0]!["input_schema"]!["properties"]!["q"]!["type"]!.GetValue<string>().Should().Be("string");

        var messages = body["messages"]!.AsArray();
        messages.Select(message => message!["role"]!.GetValue<string>()).Should().Equal("user", "assistant", "user");
        messages[0]!["content"]![0]!["text"]!.GetValue<string>().Should().Be("你好");
        messages[1]!["content"]![0]!["text"]!.GetValue<string>().Should().Be("我查一下");
        messages[1]!["content"]![1]!["type"]!.GetValue<string>().Should().Be("tool_use");
        messages[1]!["content"]![1]!["input"]!["q"]!.GetValue<string>().Should().Be("x");
        messages[2]!["content"]![0]!["type"]!.GetValue<string>().Should().Be("tool_result");
        messages[2]!["content"]![0]!["tool_use_id"]!.GetValue<string>().Should().Be("call_1");
        messages[2]!["content"]![0]!["content"]!.GetValue<string>().Should().Be("结果");
    }

    [TestMethod]
    public void ResponsesRequestConvertsToChatCompletions()
    {
        var request = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "zen/chat-only",
            instructions = "简洁回答",
            max_output_tokens = 1024,
            input = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "input_text", text = "看这张图" },
                        new { type = "input_image", image_url = "data:image/png;base64,AA==" }
                    }
                },
                new
                {
                    type = "function_call",
                    call_id = "call_2",
                    name = "lookup",
                    arguments = """{"q":"y"}"""
                },
                new { type = "function_call_output", call_id = "call_2", output = "完成" }
            },
            tools = new[]
            {
                new
                {
                    type = "function",
                    name = "lookup",
                    description = "查询",
                    parameters = new { type = "object", properties = new { q = new { type = "string" } } }
                }
            },
            tool_choice = new { type = "function", name = "lookup" },
            parallel_tool_calls = false
        }), TestEndpoint.Responses);

        var body = MagpieProtocolRequest.Build(request, "chat-upstream", "/v1/chat/completions", false, 0);

        body["model"]!.GetValue<string>().Should().Be("chat-upstream");
        body["max_tokens"]!.GetValue<int>().Should().Be(1024);
        body.ContainsKey("input").Should().BeFalse();
        body["parallel_tool_calls"]!.GetValue<bool>().Should().BeFalse();
        body["tool_choice"]!["type"]!.GetValue<string>().Should().Be("function");
        body["tool_choice"]!["function"]!["name"]!.GetValue<string>().Should().Be("lookup");
        body["tools"]![0]!["function"]!["name"]!.GetValue<string>().Should().Be("lookup");

        var messages = body["messages"]!.AsArray();
        messages.Select(message => message!["role"]!.GetValue<string>())
            .Should().Equal("system", "user", "assistant", "tool");
        messages[1]!["content"]![1]!["type"]!.GetValue<string>().Should().Be("image_url");
        messages[2]!["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>().Should().Be("""{"q":"y"}""");
        messages[3]!["tool_call_id"]!.GetValue<string>().Should().Be("call_2");
        messages[3]!["content"]!.GetValue<string>().Should().Be("完成");
    }

    [TestMethod]
    public void AnthropicRequestConvertsToResponses()
    {
        var request = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "workbuddy/claude",
            system = "系统提示",
            max_tokens = 1597,
            messages = new object[]
            {
                new { role = "user", content = "开始" },
                new
                {
                    role = "assistant",
                    content = new object[]
                    {
                        new { type = "text", text = "查询中" },
                        new
                        {
                            type = "tool_use",
                            id = "toolu_1",
                            name = "lookup",
                            input = new { q = "z" }
                        }
                    }
                },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "tool_result", tool_use_id = "toolu_1", content = "已找到" }
                    }
                }
            },
            tools = new[]
            {
                new
                {
                    name = "lookup",
                    description = "查询",
                    input_schema = new { type = "object", properties = new { q = new { type = "string" } } }
                }
            },
            tool_choice = new { type = "tool", name = "lookup" }
        }), TestEndpoint.AnthropicMessages);

        var body = MagpieProtocolRequest.Build(request, "responses-upstream", "/v1/responses", stream: true, outputLimit: 0);

        body["model"]!.GetValue<string>().Should().Be("responses-upstream");
        body["instructions"]!.GetValue<string>().Should().Be("系统提示");
        body["max_output_tokens"]!.GetValue<int>().Should().Be(1597);
        body.ContainsKey("messages").Should().BeFalse();
        body["tool_choice"]!["type"]!.GetValue<string>().Should().Be("function");
        body["tool_choice"]!["name"]!.GetValue<string>().Should().Be("lookup");
        body["tools"]![0]!["type"]!.GetValue<string>().Should().Be("function");
        body["tools"]![0]!["parameters"]!["properties"]!["q"]!.ToJsonString().Should().Be("""{"type":"string"}""");

        var input = body["input"]!.AsArray();
        input.Select(item => item!["type"]?.GetValue<string>() ?? item["role"]?.GetValue<string>())
            .Should().Equal("user", "assistant", "function_call", "function_call_output");
        input[2]!["call_id"]!.GetValue<string>().Should().Be("toolu_1");
        input[2]!["arguments"]!.GetValue<string>().Should().Be("""{"q":"z"}""");
        input[3]!["output"]!.GetValue<string>().Should().Be("已找到");
    }

    [TestMethod]
    public void AnthropicRequestUsesModelOutputLimitAndRejectsUnsupportedTools()
    {
        var chat = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "workbuddy/claude",
            messages = new[] { new { role = "user", content = "hi" } }
        }));
        var messages = MagpieProtocolRequest.Build(chat, "upstream", "/v1/messages", false, 8192);
        messages["max_tokens"]!.GetValue<int>().Should().Be(8192);

        var custom = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "zen/chat",
            input = "hi",
            tools = new[] { new { type = "custom", name = "apply_patch", description = "补丁" } }
        }), TestEndpoint.Responses);
        var convert = () => MagpieProtocolRequest.Build(custom, "upstream", "/v1/chat/completions", false, 0);
        convert.Should().Throw<NotSupportedException>().WithMessage("*custom*");
    }

    [TestMethod]
    public async Task ResponsesSseConvertsReasoningToolCallsTextAndUsage()
    {
        await using var stream = Sse(
            """{"type":"response.reasoning_summary_text.delta","delta":"思考"}""",
            """{"type":"response.output_item.added","output_index":1,"item":{"id":"fc_1","type":"function_call","call_id":"call_1","name":"lookup","arguments":""}}""",
            """{"type":"response.function_call_arguments.delta","output_index":1,"item_id":"fc_1","delta":"{\"q\":"}""",
            """{"type":"response.function_call_arguments.delta","output_index":1,"item_id":"fc_1","delta":"\"x\"}"}""",
            """{"type":"response.output_text.delta","delta":"回答"}""",
            """{"type":"response.completed","response":{"status":"completed","usage":{"input_tokens":5,"output_tokens":7,"total_tokens":12}}}""");

        var result = await MagpieProtocolResponse.ReadCompletionAsync(
            stream, "/v1/responses", "requested-model", TimeSpan.FromSeconds(5), CancellationToken.None);

        result.Model.Should().Be("requested-model");
        result.Content.Should().Be("回答");
        result.ReasoningContent.Should().Be("思考");
        result.FinishReason.Should().Be("stop");
        result.Usage.Should().Be(new Usage(5, 7, 12));
        result.ToolCalls.Should().ContainSingle().Which.Should().Be(
            new AdapterToolCall(1, "call_1", "lookup", """{"q":"x"}"""));
    }

    [TestMethod]
    public void NativeJsonResponsesConvertToTheSameCompletionShape()
    {
        var chat = MagpieProtocolResponse.ParseJson(Encoding.UTF8.GetBytes(
            """{"choices":[{"index":0,"message":{"content":"chat","tool_calls":[{"id":"c","type":"function","function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":2,"completion_tokens":3,"total_tokens":5}}"""),
            "/v1/chat/completions", "chat-model");
        chat.Content.Should().Be("chat");
        chat.FinishReason.Should().Be("tool_calls");
        chat.ToolCalls.Should().ContainSingle();
        chat.Usage.Should().Be(new Usage(2, 3, 5));

        var messages = MagpieProtocolResponse.ParseJson(Encoding.UTF8.GetBytes(
            """{"content":[{"type":"thinking","thinking":"想","signature":"sig"},{"type":"text","text":"answer"},{"type":"tool_use","id":"t","name":"lookup","input":{"q":1}}],"stop_reason":"tool_use","usage":{"input_tokens":4,"output_tokens":6}}"""),
            "/v1/messages", "messages-model");
        messages.Content.Should().Be("answer");
        messages.ReasoningContent.Should().Be("想");
        messages.ReasoningSignature.Should().Be("sig");
        messages.ToolCalls.Should().ContainSingle().Which.Index.Should().Be(2);
        messages.Usage.Should().Be(new Usage(4, 6, 10));

        var responses = MagpieProtocolResponse.ParseJson(Encoding.UTF8.GetBytes(
            """{"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},"output":[{"type":"reasoning","summary":[{"type":"summary_text","text":"推理"}]},{"type":"message","content":[{"type":"output_text","text":"partial"}]},{"type":"function_call","call_id":"r","name":"lookup","arguments":"{}"}],"usage":{"input_tokens":8,"output_tokens":9,"total_tokens":17}}"""),
            "/v1/responses", "responses-model");
        responses.Content.Should().Be("partial");
        responses.ReasoningContent.Should().Be("推理");
        responses.FinishReason.Should().Be("length");
        responses.ToolCalls.Should().ContainSingle();
        responses.Usage.Should().Be(new Usage(8, 9, 17));
    }

    [TestMethod]
    public async Task TruncatedStreamAndFailedResponseNeverBecomeSuccessfulCompletions()
    {
        await using (var truncated = Sse("""{"choices":[{"delta":{"content":"partial"},"finish_reason":""}]}"""))
        {
            var read = () => MagpieProtocolResponse.ReadCompletionAsync(
                truncated, "/v1/chat/completions", "model", TimeSpan.FromSeconds(5), CancellationToken.None);
            await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*结束标记*");
        }

        await using var failed = Sse(
            """{"type":"response.failed","response":{"status":"failed","error":{"message":"quota exhausted"}}}""");
        var chunks = new List<StreamChunk>();
        await foreach (var chunk in MagpieProtocolResponse.ReadChunksAsync(
                           failed, "/v1/responses", "model", TimeSpan.FromSeconds(5), CancellationToken.None))
            chunks.Add(chunk);
        chunks.Should().ContainSingle(chunk => chunk.Error == "quota exhausted");
        chunks.Where(chunk => chunk.FinishReason is not null).Should().BeEmpty();
    }

    [TestMethod]
    public void AnthropicAutoToolChoiceConvertsToOpenAiStrings()
    {
        var request = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "workbuddy/claude",
            max_tokens = 128,
            messages = new[] { new { role = "user", content = "go" } },
            tools = new[]
            {
                new
                {
                    name = "lookup",
                    input_schema = new { type = "object", properties = new { q = new { type = "string" } } }
                }
            },
            tool_choice = new { type = "auto" }
        }), TestEndpoint.AnthropicMessages);

        var chat = MagpieProtocolRequest.Build(request, "upstream", "/v1/chat/completions", false, 0);
        chat["tool_choice"]!.GetValue<string>().Should().Be("auto");

        var responses = MagpieProtocolRequest.Build(request, "upstream", "/v1/responses", true, 0);
        responses["tool_choice"]!.GetValue<string>().Should().Be("auto");
    }

    [TestMethod]
    public void StatefulResponsesRequestsRejectCrossProtocolConversion()
    {
        var stateful = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "zen/chat",
            previous_response_id = "resp_123",
            input = "继续"
        }), TestEndpoint.Responses);

        var convert = () => MagpieProtocolRequest.Build(
            stateful, "upstream", "/v1/chat/completions", false, 0);
        convert.Should().Throw<NotSupportedException>().WithMessage("*previous_response_id*");

        var referenced = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "zen/chat",
            input = new object[] { new { type = "item_reference", id = "msg_1" } }
        }), TestEndpoint.Responses);
        var convertReference = () => MagpieProtocolRequest.Build(
            referenced, "upstream", "/v1/messages", false, 0);
        convertReference.Should().Throw<NotSupportedException>().WithMessage("*item_reference*");

        var reasoning = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "zen/chat",
            input = new object[] { new { type = "reasoning", id = "rs_1", summary = Array.Empty<object>() } }
        }), TestEndpoint.Responses);
        var convertReasoning = () => MagpieProtocolRequest.Build(
            reasoning, "upstream", "/v1/chat/completions", false, 0);
        convertReasoning.Should().Throw<NotSupportedException>().WithMessage("*reasoning*");
    }

    [TestMethod]
    public void AlsoEndpointsRemainNativeWhenTheModelDeclaresThem()
    {
        var model = JsonNode.Parse(
            """{"npm":"@ai-sdk/openai-compatible","also":["@ai-sdk/openai"]}""")!.AsObject();

        MagpiePlatformTerminal.ResolveUpstreamEndpoint(model, null, "/v1/responses")
            .Should().Be("/v1/responses");
        MagpiePlatformTerminal.NpmForEndpoint(model, null, "/v1/responses")
            .Should().Be("@ai-sdk/openai");
        MagpiePlatformTerminal.ResolveUpstreamEndpoint(model, null, "/v1/chat/completions")
            .Should().Be("/v1/chat/completions");
        MagpiePlatformTerminal.ResolveUpstreamEndpoint(model, null, "/v1/messages")
            .Should().Be("/v1/chat/completions");

        var anthropicModel = JsonNode.Parse("""{"npm":"@ai-sdk/anthropic"}""")!.AsObject();
        MagpiePlatformTerminal.ResolveUpstreamEndpoint(
                anthropicModel, "@ai-sdk/openai-compatible", "/v1/chat/completions")
            .Should().Be("/v1/messages");
    }

    [TestMethod]
    public void AnthropicStopSequencesMapToChatStop()
    {
        var stopSequences = new[] { "END", "STOP" };
        var request = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "workbuddy/claude",
            max_tokens = 128,
            stop_sequences = stopSequences,
            messages = new[] { new { role = "user", content = "go" } }
        }), TestEndpoint.AnthropicMessages);

        var chat = MagpieProtocolRequest.Build(request, "upstream", "/v1/chat/completions", false, 0);
        chat["stop"]!.AsArray().Select(item => item!.GetValue<string>()).Should().Equal("END", "STOP");
    }

    [TestMethod]
    public void StructuredOutputMapsAcrossOpenAiProtocols()
    {
        var chatRequest = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "chat/model",
            messages = new[]
            {
                new { role = "user", content = "继续" }
            },
            response_format = new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = "answer",
                    schema = new { type = "object", properties = new { ok = new { type = "boolean" } } },
                    strict = true
                }
            }
        }));

        var responses = MagpieProtocolRequest.Build(chatRequest, "responses-upstream", "/v1/responses", false, 0);
        responses["text"]!["format"]!["type"]!.GetValue<string>().Should().Be("json_schema");
        responses["text"]!["format"]!["name"]!.GetValue<string>().Should().Be("answer");
        responses["text"]!["format"]!["schema"]!["type"]!.GetValue<string>().Should().Be("object");
        responses["text"]!["format"]!["strict"]!.GetValue<bool>().Should().BeTrue();

        var responsesRequest = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "responses/model",
            input = new object[]
            {
                new
                {
                    type = "message",
                    role = "assistant",
                    content = new[] { new { type = "output_text", text = "上次回答" } },
                    reasoning_content = "上次推理"
                },
                new { role = "user", content = "继续" }
            },
            text = new
            {
                format = new
                {
                    type = "json_schema",
                    name = "answer",
                    schema = new { type = "object" },
                    strict = true
                }
            }
        }), TestEndpoint.Responses);

        var chat = MagpieProtocolRequest.Build(responsesRequest, "chat-upstream", "/v1/chat/completions", false, 0);
        chat["response_format"]!["type"]!.GetValue<string>().Should().Be("json_schema");
        chat["response_format"]!["json_schema"]!["name"]!.GetValue<string>().Should().Be("answer");
        chat["response_format"]!["json_schema"]!["schema"]!["type"]!.GetValue<string>().Should().Be("object");
        chat["messages"]![0]!["reasoning_content"]!.GetValue<string>().Should().Be("上次推理");

        var chatWithReasoning = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "chat/model",
            messages = new object[]
            {
                new { role = "assistant", content = "上次回答", reasoning_content = "上次推理" },
                new { role = "user", content = "继续" }
            }
        }));
        var convertReasoning = () => MagpieProtocolRequest.Build(
            chatWithReasoning, "responses-upstream", "/v1/responses", false, 0);
        convertReasoning.Should().Throw<NotSupportedException>().WithMessage("*reasoning*");
    }

    [TestMethod]
    public void AnthropicDisableParallelToolChoiceMapsToOpenAiFlag()
    {
        var request = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "workbuddy/claude",
            max_tokens = 128,
            messages = new[] { new { role = "user", content = "go" } },
            tools = new[]
            {
                new
                {
                    name = "lookup",
                    input_schema = new { type = "object", properties = new { q = new { type = "string" } } }
                }
            },
            tool_choice = new { type = "auto", disable_parallel_tool_use = true }
        }), TestEndpoint.AnthropicMessages);

        var chat = MagpieProtocolRequest.Build(request, "upstream", "/v1/chat/completions", false, 0);
        chat["tool_choice"]!.GetValue<string>().Should().Be("auto");
        chat["parallel_tool_calls"]!.GetValue<bool>().Should().BeFalse();

        var responses = MagpieProtocolRequest.Build(request, "upstream", "/v1/responses", true, 0);
        responses["tool_choice"]!.GetValue<string>().Should().Be("auto");
        responses["parallel_tool_calls"]!.GetValue<bool>().Should().BeFalse();
    }

    [TestMethod]
    public void AnthropicThinkingHistoryRejectsCrossProtocolConversion()
    {
        var request = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "workbuddy/claude",
            max_tokens = 128,
            messages = new object[]
            {
                new { role = "user", content = "go" },
                new
                {
                    role = "assistant",
                    content = new object[]
                    {
                        new { type = "thinking", thinking = "推理", signature = "sig" },
                        new { type = "text", text = "回答" }
                    }
                },
                new { role = "user", content = "继续" }
            }
        }), TestEndpoint.AnthropicMessages);

        var convert = () => MagpieProtocolRequest.Build(
            request, "chat-upstream", "/v1/chat/completions", false, 0);
        convert.Should().Throw<NotSupportedException>().WithMessage("*thinking*");
    }

    [TestMethod]
    public void AnthropicTargetOmitsToolChoiceWhenRequestHasNoTools()
    {
        var request = RequestParser.Parse(JsonSerializer.SerializeToElement(new
        {
            model = "chat/model",
            parallel_tool_calls = false,
            messages = new[] { new { role = "user", content = "go" } }
        }));

        var messages = MagpieProtocolRequest.Build(request, "upstream", "/v1/messages", false, 4096);

        messages.ContainsKey("tools").Should().BeFalse();
        messages.ContainsKey("tool_choice").Should().BeFalse();
    }

    [TestMethod]
    public void NonTerminalOrCancelledResponsesJsonIsRejected()
    {
        var cancelled = () => MagpieProtocolResponse.ParseJson(
            Encoding.UTF8.GetBytes("""{"status":"cancelled","output":[]}"""),
            "/v1/responses", "model");
        cancelled.Should().Throw<InvalidDataException>().WithMessage("*取消*");

        var inProgress = () => MagpieProtocolResponse.ParseJson(
            Encoding.UTF8.GetBytes("""{"status":"in_progress","output":[]}"""),
            "/v1/responses", "model");
        inProgress.Should().Throw<InvalidDataException>().WithMessage("*未完成*");
    }

    [TestMethod]
    public async Task ChatDoneWithoutFinishReasonOrToolNameIsRejected()
    {
        await using (var done = Sse(
                         """{"choices":[{"index":0,"delta":{"content":"partial"},"finish_reason":null}]}""",
                         """[DONE]"""))
        {
            Func<Task> read = async () =>
            {
                await foreach (var _ in MagpieProtocolResponse.ReadChunksAsync(
                                   done, "/v1/chat/completions", "model",
                                   TimeSpan.FromSeconds(5), CancellationToken.None))
                {
                }
            };
            await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*完成原因*");
        }

        await using var unnamed = Sse(
            """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"arguments":"{}"}}]},"finish_reason":"tool_calls"}]}""",
            """[DONE]""");
        var unnamedRead = () => MagpieProtocolResponse.ReadCompletionAsync(
            unnamed, "/v1/chat/completions", "model", TimeSpan.FromSeconds(5), CancellationToken.None);
        await unnamedRead.Should().ThrowAsync<InvalidDataException>().WithMessage("*名称*");
    }

    [TestMethod]
    public async Task RefusalsRemainVisibleAcrossProtocols()
    {
        var chat = MagpieProtocolResponse.ParseJson(Encoding.UTF8.GetBytes(
            """{"choices":[{"index":0,"message":{"content":null,"refusal":"无法回答"},"finish_reason":"stop"}]}"""),
            "/v1/chat/completions", "model");
        chat.Content.Should().Be("无法回答");

        await using (var responses = Sse(
                         """{"type":"response.refusal.delta","delta":"无法回答"}""",
                         """{"type":"response.completed","response":{"status":"completed","output":[]}}"""))
        {
            var completion = await MagpieProtocolResponse.ReadCompletionAsync(
                responses, "/v1/responses", "model", TimeSpan.FromSeconds(5), CancellationToken.None);
            completion.Content.Should().Be("无法回答");
        }

        await using var responsesJson = new MemoryStream(Encoding.UTF8.GetBytes(
            """{"status":"completed","output":[{"type":"message","content":[{"type":"refusal","refusal":"拒绝回答"}]}]}"""));
        var parsed = MagpieProtocolResponse.ParseJson(
            responsesJson.ToArray(), "/v1/responses", "model");
        parsed.Content.Should().Be("拒绝回答");
    }

    [TestMethod]
    public async Task ResponseToolArgumentsProvidedOnlyAtItemDoneAreEmittedOnce()
    {
        await using var stream = Sse(
            """{"type":"response.output_item.added","output_index":1,"item":{"id":"fc_1","type":"function_call","call_id":"call_1","name":"lookup","arguments":""}}""",
            """{"type":"response.output_item.done","output_index":1,"item":{"id":"fc_1","type":"function_call","call_id":"call_1","name":"lookup","arguments":"{\"q\":\"x\"}"}}""",
            """{"type":"response.completed","response":{"status":"completed","output":[{"id":"fc_1","type":"function_call","call_id":"call_1","name":"lookup","arguments":"{\"q\":\"x\"}"}]}}""");

        var completion = await MagpieProtocolResponse.ReadCompletionAsync(
            stream, "/v1/responses", "model", TimeSpan.FromSeconds(5), CancellationToken.None);

        completion.ToolCalls.Should().ContainSingle().Which.Should().Be(
            new AdapterToolCall(1, "call_1", "lookup", """{"q":"x"}"""));
    }

    private static MemoryStream Sse(params string[] frames)
        => new(Encoding.UTF8.GetBytes(string.Concat(frames.Select(
            frame => $"data: {frame}\n\n"))));
}
