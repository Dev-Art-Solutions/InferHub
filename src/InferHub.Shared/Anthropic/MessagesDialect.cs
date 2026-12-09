using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Shared.Ollama;

namespace InferHub.Shared.Anthropic;

/// <summary>
/// Anthropic's Messages API as a <em>client-facing</em> dialect (phase 168): a <c>POST /v1/messages</c> body in, an
/// Ollama chat body out, and the answer back in Anthropic's shape. The mirror of <see cref="AnthropicTranslator"/>,
/// which speaks the same API upstream.
/// </summary>
/// <remarks>
/// Pure and shared for 37's reason: the hub and a solo node serve this route, and a <c>stop_reason</c> that differs
/// between them is a client that works against one and fails against the other. Nothing here is kept (rule 7): the
/// API is stateless by design, so there was nothing to refuse.
/// </remarks>
public static class MessagesTranslator
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public const string EndTurn = "end_turn";
    public const string MaxTokens = "max_tokens";
    public const string ToolUse = "tool_use";

    public static string NewMessageId() => "msg_" + Guid.NewGuid().ToString("N")[..24];

    /// <summary>The request as the mesh runs it, and the three things the edge needs to answer it.</summary>
    public sealed record Call(string OllamaJson, string Model, bool Stream, bool Thinking);

    public static Call ToOllamaChat(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new AnthropicRequestException("request body is required");
        }

        JsonElement root;

        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new AnthropicRequestException($"invalid JSON: {ex.Message}");
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new AnthropicRequestException("request body must be a JSON object");
        }

        var model = Text(root, "model");

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new AnthropicRequestException("model: Field required");
        }

        // Required by the API this is, and what bounds an answer on a model that would otherwise run to its context.
        if (!root.TryGetProperty("max_tokens", out var maxTokens) || maxTokens.ValueKind != JsonValueKind.Number
            || !maxTokens.TryGetInt32(out var limit) || limit < 1)
        {
            throw new AnthropicRequestException("max_tokens: Field required, a positive integer");
        }

        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array
            || messages.GetArrayLength() == 0)
        {
            throw new AnthropicRequestException("messages: Field required and must not be empty");
        }

        var translated = new JsonArray();

        if (SystemText(root) is { Length: > 0 } system)
        {
            translated.Add(new JsonObject { ["role"] = "system", ["content"] = system });
        }

        var toolNames = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var message in messages.EnumerateArray())
        {
            AppendMessage(translated, message, toolNames);
        }

        var stream = root.TryGetProperty("stream", out var streamElement) && streamElement.ValueKind == JsonValueKind.True;

        var ollama = new JsonObject
        {
            ["model"] = model,
            ["messages"] = translated,
            ["stream"] = stream
        };

        var options = new JsonObject { ["num_predict"] = limit };

        if (Number(root, "temperature") is { } temperature) options["temperature"] = temperature;
        if (Number(root, "top_p") is { } topP) options["top_p"] = topP;
        if (root.TryGetProperty("top_k", out var topK) && topK.TryGetInt32(out var k)) options["top_k"] = k;

        if (root.TryGetProperty("stop_sequences", out var stops) && stops.ValueKind == JsonValueKind.Array && stops.GetArrayLength() > 0)
        {
            options["stop"] = JsonNode.Parse(stops.GetRawText());
        }

        ollama["options"] = options;

        var choice = ToolChoice(root);

        if (choice != "none" && Tools(root) is { Count: > 0 } tools)
        {
            ollama["tools"] = tools;

            if (choice == "any")
            {
                ollama["tool_choice"] = "required";
            }
            else if (choice is not null and not "auto")
            {
                ollama["tool_choice"] = new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = choice }
                };
            }
        }

        if (OutputSchema(root) is { } schema)
        {
            ollama["format"] = schema;
        }

        return new Call(ollama.ToJsonString(JsonOptions), model, stream, AsksForThinking(root));
    }

    /// <summary>The whole answer as one Anthropic message.</summary>
    public static string ToMessage(ChatResponse ollama, string id, string model, bool thinking)
    {
        var content = new JsonArray();

        if (thinking && ThinkingOf(ollama.Message) is { Length: > 0 } thought)
        {
            content.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = thought, ["signature"] = "" });
        }

        if (ollama.Message?.Content is { Length: > 0 } text)
        {
            content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        }

        var calls = ToolCalls(ollama.Message);

        foreach (var call in calls)
        {
            content.Add(new JsonObject
            {
                ["type"] = "tool_use",
                ["id"] = call.Id,
                ["name"] = call.Name,
                ["input"] = JsonNode.Parse(call.InputJson)
            });
        }

        return new JsonObject
        {
            ["id"] = id,
            ["type"] = "message",
            ["role"] = "assistant",
            ["model"] = model,
            ["content"] = content,
            ["stop_reason"] = StopReason(ollama, calls.Count > 0),
            ["stop_sequence"] = null,
            ["usage"] = Usage(ollama.PromptEvalCount, ollama.EvalCount)
        }.ToJsonString(JsonOptions);
    }

    /// <summary>
    /// The model list in Anthropic's shape, for a caller that says it speaks this dialect on the path both share.
    /// </summary>
    public static string ToModelList(IEnumerable<string> names)
    {
        var data = new JsonArray();
        string? first = null, last = null;
        var created = DateTimeOffset.UnixEpoch.ToString("yyyy-MM-ddTHH:mm:ssZ");

        foreach (var name in names)
        {
            first ??= name;
            last = name;
            data.Add(new JsonObject { ["type"] = "model", ["id"] = name, ["display_name"] = name, ["created_at"] = created });
        }

        return new JsonObject { ["data"] = data, ["has_more"] = false, ["first_id"] = first, ["last_id"] = last }
            .ToJsonString(JsonOptions);
    }

    internal static string StopReason(ChatResponse ollama, bool hasToolCalls)
    {
        if (hasToolCalls)
        {
            return ToolUse;
        }

        return ollama.AdditionalProperties is { } extras
               && extras.TryGetValue("done_reason", out var reason)
               && reason.ValueKind == JsonValueKind.String
               && string.Equals(reason.GetString(), "length", StringComparison.OrdinalIgnoreCase)
            ? MaxTokens
            : EndTurn;
    }

    /// <summary>
    /// Both counts are required by the schema, so a backend that reported none reads zero. The input count is known
    /// only when the answer ends: Ollama reports it on its last chunk.
    /// </summary>
    internal static JsonObject Usage(int? promptTokens, int? evalTokens)
        => new() { ["input_tokens"] = promptTokens ?? 0, ["output_tokens"] = evalTokens ?? 0 };

    internal static string? ThinkingOf(ChatMessage? message)
        => message?.AdditionalProperties is { } extras
           && extras.TryGetValue("thinking", out var thinking)
           && thinking.ValueKind == JsonValueKind.String
            ? thinking.GetString()
            : null;

    internal readonly record struct ToolCall(string Id, string Name, string InputJson);

    /// <param name="mintPrefix">Phase 169: the prefix of an id minted for a call the backend gave none — each dialect has its own.</param>
    internal static IReadOnlyList<ToolCall> ToolCalls(ChatMessage? message, string mintPrefix = "toolu_")
    {
        if (message?.AdditionalProperties is not { } extras
            || !extras.TryGetValue("tool_calls", out var toolCalls)
            || toolCalls.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var calls = new List<ToolCall>();

        foreach (var call in toolCalls.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object
                || !call.TryGetProperty("function", out var function)
                || function.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            // Ollama mints an id on newer versions and none on older ones; the id only has to pair a result to its call.
            var id = Text(call, "id") is { Length: > 0 } given ? given : mintPrefix + Guid.NewGuid().ToString("N")[..24];

            calls.Add(new ToolCall(id, Text(function, "name") ?? string.Empty, InputJson(function)));
        }

        return calls;
    }

    // `input` is an object on this API. Ollama sends one; an OpenAI-shaped upstream behind a node may send a string.
    private static string InputJson(JsonElement function)
    {
        if (!function.TryGetProperty("arguments", out var arguments))
        {
            return "{}";
        }

        if (arguments.ValueKind == JsonValueKind.Object)
        {
            return arguments.GetRawText();
        }

        if (arguments.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var parsed = JsonDocument.Parse(arguments.GetString() ?? "{}");

                if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return parsed.RootElement.GetRawText();
                }
            }
            catch (JsonException)
            {
            }
        }

        return "{}";
    }

    private static void AppendMessage(JsonArray translated, JsonElement message, Dictionary<string, string> toolNames)
    {
        if (message.ValueKind != JsonValueKind.Object)
        {
            throw new AnthropicRequestException("messages: each message must be an object");
        }

        var role = Text(message, "role");

        if (role is not ("user" or "assistant"))
        {
            throw new AnthropicRequestException($"messages: role must be 'user' or 'assistant', not '{role ?? "null"}'");
        }

        if (!message.TryGetProperty("content", out var content))
        {
            throw new AnthropicRequestException("messages: content is required");
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            translated.Add(new JsonObject { ["role"] = role, ["content"] = content.GetString() });
            return;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            throw new AnthropicRequestException("messages: content must be a string or an array of content blocks");
        }

        var text = new List<string>();
        var images = new JsonArray();
        var calls = new JsonArray();

        foreach (var block in content.EnumerateArray())
        {
            var type = block.ValueKind == JsonValueKind.Object ? Text(block, "type") : null;

            switch (type)
            {
                case "text":
                    if (Text(block, "text") is { Length: > 0 } part)
                    {
                        text.Add(part);
                    }

                    break;

                case "image":
                    images.Add(Image(block));
                    break;

                case "tool_use" when role == "assistant":
                    var id = Text(block, "id") ?? string.Empty;
                    var name = Text(block, "name") ?? string.Empty;
                    toolNames[id] = name;

                    calls.Add(new JsonObject
                    {
                        ["id"] = id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = name,
                            ["arguments"] = block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object
                                ? JsonNode.Parse(input.GetRawText())
                                : new JsonObject()
                        }
                    });
                    break;

                case "tool_result" when role == "user":
                    AppendToolResult(translated, block, toolNames, images);
                    break;

                // A model's earlier thinking is not text it said, and a local model cannot check a signature.
                case "thinking" or "redacted_thinking":
                    break;

                default:
                    throw new AnthropicRequestException(
                        $"messages: a content block of type '{type ?? "unknown"}' in a {role} message is not supported; "
                        + "text, image, tool_use and tool_result are");
            }
        }

        var hasText = text.Count > 0;

        // A user turn that only carried tool results has already become tool messages.
        if (!hasText && images.Count == 0 && calls.Count == 0)
        {
            return;
        }

        var item = new JsonObject { ["role"] = role, ["content"] = string.Join("\n", text) };

        if (images.Count > 0)
        {
            item["images"] = images;
        }

        if (calls.Count > 0)
        {
            item["tool_calls"] = calls;
        }

        translated.Add(item);
    }

    private static void AppendToolResult(JsonArray translated, JsonElement block, Dictionary<string, string> toolNames, JsonArray images)
    {
        var id = Text(block, "tool_use_id") ?? string.Empty;
        var parts = new List<string>();

        if (block.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String)
            {
                parts.Add(content.GetString() ?? string.Empty);
            }
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray())
                {
                    var type = part.ValueKind == JsonValueKind.Object ? Text(part, "type") : null;

                    if (type == "text")
                    {
                        parts.Add(Text(part, "text") ?? string.Empty);
                    }
                    else if (type == "image")
                    {
                        // Ollama's tool message has no pictures; they ride on the user message that follows it.
                        images.Add(Image(part));
                    }
                    else
                    {
                        throw new AnthropicRequestException(
                            $"messages: a tool_result part of type '{type ?? "unknown"}' is not supported; text and image are");
                    }
                }
            }
        }

        var result = new JsonObject
        {
            ["role"] = "tool",
            ["content"] = string.Join("\n", parts),
            ["tool_call_id"] = id
        };

        if (toolNames.TryGetValue(id, out var name))
        {
            result["tool_name"] = name;
        }

        translated.Add(result);
    }

    /// <summary>Base64 only, for 29 D2's reason: a hub that fetched a caller's URL would be an SSRF proxy.</summary>
    private static JsonNode Image(JsonElement block)
    {
        if (!block.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.Object)
        {
            throw new AnthropicRequestException("messages: an image block needs a source");
        }

        if (Text(source, "type") != "base64")
        {
            throw new AnthropicRequestException(
                "messages: an image source must be of type 'base64'; this server does not fetch remote images");
        }

        var data = Text(source, "data");

        if (string.IsNullOrEmpty(data) || !Convert.TryFromBase64String(data, new byte[data.Length], out _))
        {
            throw new AnthropicRequestException("messages: an image source does not carry valid base64 data");
        }

        return JsonValue.Create(data);
    }

    private static string? SystemText(JsonElement root)
    {
        if (!root.TryGetProperty("system", out var system))
        {
            return null;
        }

        if (system.ValueKind == JsonValueKind.String)
        {
            return system.GetString();
        }

        if (system.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var parts = new List<string>();

        foreach (var block in system.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object && Text(block, "type") == "text" && Text(block, "text") is { Length: > 0 } text)
            {
                parts.Add(text);
            }
        }

        return string.Join("\n\n", parts);
    }

    private static JsonArray? Tools(JsonElement root)
    {
        if (!root.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var translated = new JsonArray();

        foreach (var tool in tools.EnumerateArray())
        {
            var type = Text(tool, "type");

            // A server tool (web search, code execution) runs at Anthropic. Nothing here runs it, and a model told it
            // has a tool nobody will execute answers worse than one told nothing.
            if (type is not (null or "custom"))
            {
                throw new AnthropicRequestException(
                    $"tools: the server tool '{type}' is not supported; only tools with a name and an input_schema are");
            }

            var function = new JsonObject { ["name"] = Text(tool, "name") ?? string.Empty };

            if (Text(tool, "description") is { } description)
            {
                function["description"] = description;
            }

            function["parameters"] = tool.TryGetProperty("input_schema", out var schema) && schema.ValueKind == JsonValueKind.Object
                ? JsonNode.Parse(schema.GetRawText())
                : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };

            translated.Add(new JsonObject { ["type"] = "function", ["function"] = function });
        }

        return translated;
    }

    /// <summary><c>auto</c>, <c>any</c>, <c>none</c>, a tool's name, or null when the request named no choice.</summary>
    private static string? ToolChoice(JsonElement root)
    {
        if (!root.TryGetProperty("tool_choice", out var choice) || choice.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return Text(choice, "type") switch
        {
            "tool" => Text(choice, "name") ?? "auto",
            { } type => type,
            null => null
        };
    }

    private static JsonNode? OutputSchema(JsonElement root)
    {
        var format = root.TryGetProperty("output_config", out var config) && config.ValueKind == JsonValueKind.Object
                     && config.TryGetProperty("format", out var nested)
            ? nested
            : root.TryGetProperty("output_format", out var flat) ? flat : default;

        return format.ValueKind == JsonValueKind.Object
               && Text(format, "type") == "json_schema"
               && format.TryGetProperty("schema", out var schema)
               && schema.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(schema.GetRawText())
            : null;
    }

    private static bool AsksForThinking(JsonElement root)
        => root.TryGetProperty("thinking", out var thinking)
           && thinking.ValueKind == JsonValueKind.Object
           && Text(thinking, "type") is "enabled" or "adaptive";

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double? Number(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
}

/// <summary>
/// One answer as Anthropic's stream of named events. Holds what a stream carries between chunks — which block is
/// open, whether a tool was called — and nothing about HTTP: each method returns whole SSE frames a host writes.
/// </summary>
public sealed class MessagesStream(string id, string model, bool thinking)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public const string ContentType = "text/event-stream";

    private bool started;
    private bool sawToolCalls;
    private string? open;
    private int index = -1;

    /// <summary>The frames one Ollama chunk becomes. Empty for a chunk that says nothing.</summary>
    public IReadOnlyList<string> Frames(string ollamaJson)
    {
        ChatResponse? ollama;

        try
        {
            ollama = JsonSerializer.Deserialize<ChatResponse>(ollamaJson, JsonOptions);
        }
        catch (JsonException)
        {
            return [];
        }

        if (ollama is null)
        {
            return [];
        }

        var frames = new List<string>();
        Start(frames);

        if (thinking && MessagesTranslator.ThinkingOf(ollama.Message) is { Length: > 0 } thought)
        {
            Open(frames, "thinking");
            frames.Add(Delta(new JsonObject { ["type"] = "thinking_delta", ["thinking"] = thought }));
        }

        if (ollama.Message?.Content is { Length: > 0 } text)
        {
            Open(frames, "text");
            frames.Add(Delta(new JsonObject { ["type"] = "text_delta", ["text"] = text }));
        }

        // Ollama sends a call whole, on whichever chunk it lands (27). It goes out whole: one block, one delta.
        foreach (var call in MessagesTranslator.ToolCalls(ollama.Message))
        {
            Close(frames);
            sawToolCalls = true;
            index++;

            frames.Add(Frame("content_block_start", new JsonObject
            {
                ["type"] = "content_block_start",
                ["index"] = index,
                ["content_block"] = new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = call.Id,
                    ["name"] = call.Name,
                    ["input"] = new JsonObject()
                }
            }));
            frames.Add(Delta(new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = call.InputJson }));
            frames.Add(Stop());
        }

        if (ollama.Done == true)
        {
            Close(frames);

            frames.Add(Frame("message_delta", new JsonObject
            {
                ["type"] = "message_delta",
                ["delta"] = new JsonObject
                {
                    ["stop_reason"] = MessagesTranslator.StopReason(ollama, sawToolCalls),
                    ["stop_sequence"] = null
                },
                ["usage"] = MessagesTranslator.Usage(ollama.PromptEvalCount, ollama.EvalCount)
            }));
            frames.Add(Frame("message_stop", new JsonObject { ["type"] = "message_stop" }));
        }

        return frames;
    }

    /// <summary>
    /// The ending of a stream that failed after its first byte. Anthropic's own <c>error</c> event, which its SDKs
    /// raise on: an answer cut short must not read as one that finished.
    /// </summary>
    public static string ErrorFrame(string message, int status = 502)
        => Frame("error", JsonNode.Parse(AnthropicErrors.Envelope(message, status))!);

    private void Start(List<string> frames)
    {
        if (started)
        {
            return;
        }

        started = true;

        frames.Add(Frame("message_start", new JsonObject
        {
            ["type"] = "message_start",
            ["message"] = new JsonObject
            {
                ["id"] = id,
                ["type"] = "message",
                ["role"] = "assistant",
                ["model"] = model,
                ["content"] = new JsonArray(),
                ["stop_reason"] = null,
                ["stop_sequence"] = null,
                ["usage"] = MessagesTranslator.Usage(null, null)
            }
        }));
    }

    private void Open(List<string> frames, string type)
    {
        if (open == type)
        {
            return;
        }

        Close(frames);
        open = type;
        index++;

        frames.Add(Frame("content_block_start", new JsonObject
        {
            ["type"] = "content_block_start",
            ["index"] = index,
            ["content_block"] = type == "thinking"
                ? new JsonObject { ["type"] = "thinking", ["thinking"] = "", ["signature"] = "" }
                : new JsonObject { ["type"] = "text", ["text"] = "" }
        }));
    }

    private void Close(List<string> frames)
    {
        if (open is null)
        {
            return;
        }

        open = null;
        frames.Add(Stop());
    }

    private string Delta(JsonObject delta)
        => Frame("content_block_delta", new JsonObject { ["type"] = "content_block_delta", ["index"] = index, ["delta"] = delta });

    private string Stop()
        => Frame("content_block_stop", new JsonObject { ["type"] = "content_block_stop", ["index"] = index });

    private static string Frame(string name, JsonNode payload)
        => $"event: {name}\ndata: {payload.ToJsonString(JsonOptions)}\n\n";
}

/// <summary>Anthropic's error envelope, written: <c>{"type":"error","error":{"type":…,"message":…}}</c>.</summary>
public static class AnthropicErrors
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The header every Anthropic SDK sends, and the one way to tell this dialect on a path two dialects share.</summary>
    public const string VersionHeader = "anthropic-version";

    /// <summary>Where an Anthropic client puts its key. <c>Authorization: Bearer</c> is accepted beside it.</summary>
    public const string KeyHeader = "x-api-key";

    /// <summary>
    /// Why <c>/v1/messages/count_tokens</c> is refused and not estimated: a number from the wrong tokenizer is one a
    /// client budgets a context against. One sentence for both hosts.
    /// </summary>
    public const string NoTokenCount =
        "counting tokens is not supported: this server has no tokenizer for the models it serves; "
        + "the counts of a request are in the usage of its answer";

    public static string Envelope(string message, int status)
        => new JsonObject
        {
            ["type"] = "error",
            ["error"] = new JsonObject { ["type"] = TypeFor(status), ["message"] = message }
        }.ToJsonString(JsonOptions);

    /// <summary>The vocabulary the SDKs map to their exception types. A 503 here is their <c>overloaded_error</c>.</summary>
    public static string TypeFor(int status) => status switch
    {
        400 => "invalid_request_error",
        401 => "authentication_error",
        402 => "billing_error",
        403 => "permission_error",
        404 => "not_found_error",
        413 => "request_too_large",
        429 => "rate_limit_error",
        503 or 529 => "overloaded_error",
        504 => "timeout_error",
        _ => "api_error"
    };
}

/// <summary>A request this dialect refuses, with the status it is refused with.</summary>
public sealed class AnthropicRequestException(string message, int statusCode = 400) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
