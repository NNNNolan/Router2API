using System.Text.Json;
using System.Text.Json.Nodes;
using System.Reflection;
using Router.Host.Plugins;

namespace Router.Host.Api;

internal static class MagpieMcp
{
    private sealed record ExposedTool(string Name, string PluginKey, string ToolName, string Description, JsonNode? Schema);

    public static void Map(WebApplication app)
    {
        app.MapPost("/mcp/magpie/tools", (HttpContext context, PluginCatalog catalog, CancellationToken token)
            => HandleAsync(context, catalog, null, token));
        app.MapPost("/mcp/magpie/tools/{pluginKey}", (HttpContext context, string pluginKey, PluginCatalog catalog, CancellationToken token)
            => HandleAsync(context, catalog, pluginKey, token));
    }

    private static async Task<IResult> HandleAsync(HttpContext context, PluginCatalog catalog, string? pluginKey, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (pluginKey is not null && !PluginCatalog.SafePluginKey(pluginKey))
            return Results.NotFound();
        JsonNode? payload;
        try { payload = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: token); }
        catch (JsonException) { return Results.Json(Error(JsonValue.Create(0), -32700, "Parse error")); }
        if (payload is not JsonObject request)
            return Results.Json(Error(JsonValue.Create(0), -32600, "Invalid Request"));

        var hasId = request.TryGetPropertyValue("id", out var idNode);
        var method = request["method"]?.ToString();
        if (string.IsNullOrEmpty(method))
            return hasId ? Results.Json(Error(idNode, -32600, "Invalid Request")) : Results.StatusCode(StatusCodes.Status202Accepted);
        if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal))
            return Results.StatusCode(StatusCodes.Status202Accepted);

        var parameters = request["params"] as JsonObject;
        return method switch
        {
            "initialize" => Results.Json(Success(idNode, Initialize(parameters))),
            "ping" => Results.Json(Success(idNode, new JsonObject())),
            "tools/list" => Results.Json(Success(idNode, new JsonObject
            {
                ["tools"] = new JsonArray(Tools(catalog, pluginKey).Select(tool =>
                {
                    var row = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["inputSchema"] = tool.Schema?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
                    };
                    return (JsonNode)row;
                }).ToArray())
            })),
            "tools/call" => await CallAsync(idNode, parameters, catalog, pluginKey, token),
            _ => Results.Json(Error(idNode, -32601, "Method not found"))
        };
    }

    private static JsonObject Initialize(JsonObject? parameters)
    {
        var requested = parameters?["protocolVersion"]?.ToString();
        var version = typeof(MagpieMcp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+', 2)[0] ?? "dev";
        return new JsonObject
        {
            ["protocolVersion"] = string.IsNullOrWhiteSpace(requested) ? "2024-11-05" : requested,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "router2api-magpie",
                ["version"] = version
            }
        };
    }

    private static async Task<IResult> CallAsync(JsonNode? id, JsonObject? parameters, PluginCatalog catalog, string? pluginKey,
        CancellationToken token)
    {
        var name = parameters?["name"]?.ToString();
        if (string.IsNullOrWhiteSpace(name))
            return Results.Json(Error(id, -32602, "Invalid params"));
        var tool = Tools(catalog, pluginKey).FirstOrDefault(item => item.Name == name);
        if (tool is null)
            return Results.Json(Error(id, -32602, $"Unknown tool: {name}"));
        if (catalog.ActiveMagpieHost is not { } host)
            return Results.Json(Error(id, -32602, $"Unknown tool: {name}"));
        var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
        try
        {
            var result = await host.CallToolAsync(tool.PluginKey, tool.ToolName, arguments, 60_000, "mcp", token);
            var text = result?["text"]?.ToString() ?? "";
            return Results.Json(Success(id, ToolResult(text, false)));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var message = exception.Message.Length > 2000 ? exception.Message[..2000] : exception.Message;
            return Results.Json(Success(id, ToolResult("Magpie 工具调用失败：" + message, true)));
        }
    }

    private static JsonObject ToolResult(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError
    };

    private static JsonObject Success(JsonNode? id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = result
    };

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private static List<ExposedTool> Tools(PluginCatalog catalog, string? pluginKey)
    {
        if (catalog.ActiveMagpieHost is not { } host) return [];
        var tools = new List<ExposedTool>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in host.LoadedPackages.Values.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (pluginKey is not null && !package.Key.Equals(pluginKey, StringComparison.OrdinalIgnoreCase)) continue;
            var shortName = ShortName(package.Spec, package.Key);
            foreach (var item in package.Tools.OfType<JsonObject>())
            {
                var rawName = item["name"]?.ToString();
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                var name = BuildName(shortName, Sanitize(rawName), used);
                tools.Add(new ExposedTool(name, package.Key, rawName,
                    item["description"]?.ToString() ?? "", item["schema"]?.DeepClone()));
            }
        }
        return tools;
    }

    internal static string ShortName(string spec, string pluginKey)
    {
        var value = spec;
        var slash = value.LastIndexOf('/');
        if (slash >= 0) value = value[(slash + 1)..];
        foreach (var prefix in new[] { "middleware-", "opencode-", "tools-", "page-", "agent-" })
            if (value.StartsWith(prefix, StringComparison.Ordinal))
            {
                value = value[prefix.Length..];
                break;
            }
        value = Sanitize(value).ToLowerInvariant().Trim('-');
        if (value.Length == 0) value = Sanitize(pluginKey).ToLowerInvariant().Trim('-');
        if (value.Length == 0) value = "plugin";
        if (value.Length > 24) value = value[..24].TrimEnd('-', '_');
        return value.Length == 0 ? "plugin" : value;
    }

    private static string Sanitize(string value)
    {
        var chars = value.Trim().Select(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '-' ? character : '_').ToArray();
        return new string(chars);
    }

    private static string BuildName(string shortName, string toolName, HashSet<string> used)
    {
        const int maxLength = 64;
        var prefix = shortName.Length > 24 ? shortName[..24].TrimEnd('-', '_') : shortName;
        if (prefix.Length == 0) prefix = "plugin";
        var room = maxLength - prefix.Length - 1;
        var tool = toolName.Length > room ? toolName[..room] : toolName;
        if (tool.Length == 0) tool = "tool";
        var candidate = prefix + "_" + tool;
        if (used.Add(candidate)) return candidate;
        for (var suffix = 2; ; suffix++)
        {
            var tag = "_" + suffix;
            var keep = Math.Max(1, maxLength - tag.Length);
            var baseName = candidate.Length > keep ? candidate[..keep] : candidate;
            var next = baseName + tag;
            if (used.Add(next)) return next;
        }
    }
}
