using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Shared.Anthropic;
using InferHub.Shared.Ollama;

namespace InferHub.Shared.OpenAi;

/// <summary>
/// OpenAI's Responses API as a <em>client-facing</em> dialect (phase 169): a <c>POST /v1/responses</c> body in, an
/// Ollama chat body out, and the answer back as a <c>response</c> object. The other direction — this fleet asking
/// ChatGPT in the same API — is <c>ChatGpt/ChatGptResponsesClient</c> (103), and the two share no code on purpose:
/// that one is typed for the subset ChatGPT takes, a client's request is the whole API.
/// </summary>
/// <remarks>
/// Pure and shared for 37's reason, as 168's <see cref="MessagesTranslator"/> is. Nothing is kept (rule 7), so a
/// response is answered with <c>store: false</c> whatever was asked, and only what would need a kept response —
/// <c>previous_response_id</c>, an <c>item_reference</c>, a fetch by id — is refused.
/// </remarks>
public static class ResponsesTranslator
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Why anything that needs a kept response is refused. One sentence for both hosts and every route.</summary>
    public const string NothingKept =
        "this server keeps no responses, so none can be fetched, continued or referenced by id; "
        + "send the whole conversation as input items (as a client with store: false does)";

    /// <summary>Why <c>/v1/responses/input_tokens</c> is refused and not estimated — 168 D6's reason, in this dialect.</summary>
    public const string NoTokenCount =
        "counting input tokens is not supported: this server has no tokenizer for the models it serves; "
        + "the counts of a request are in the usage of its response";

    public static string NewResponseId() => "resp_" + Hex(32);

    internal static string NewItemId(string prefix) => prefix + "_" + Hex(32);

    private static string Hex(int length) => (Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"))[..length];

    /// <summary>
    /// The request as the mesh runs it, and what the edge needs to answer it. <c>Settings</c> is the part of the
    /// request a response object echoes (instructions, tools, sampling), so both the blocking answer and a
    /// stream's first and last events can carry it without reading the body again.
    /// </summary>
    /// <param name="Namespaces">Which namespace each function the model was shown belongs to, for the ones that came
    /// from a <c>namespace</c> tool: a call to one is answered with its namespace, which is how the client finds it.</param>
    /// <param name="Withheld">The hosted tools the request offered and the model was not shown (D6), by type.</param>
    public sealed record Call(
        string OllamaJson,
        string Model,
        bool Stream,
        JsonObject Settings,
        IReadOnlyDictionary<string, string> Namespaces,
        IReadOnlyList<string> Withheld);

    /// <summary>The header naming the hosted tools a request offered and the model was not shown (D6).</summary>
    public const string WithheldHeader = "X-InferHub-Tools-Withheld";

    /// <summary>
    /// Tools that run at OpenAI. Offered, they are withheld from the model and named in <see cref="WithheldHeader"/>;
    /// demanded by <c>tool_choice</c>, they are refused. Every other type that is not a function — a tool the client
    /// itself runs in its own grammar (<c>custom</c>, <c>local_shell</c>, <c>shell</c>, <c>apply_patch</c>,
    /// computer use) — is refused, because a client that offers it is counting on the model to use it.
    /// </summary>
    private static readonly HashSet<string> HostedTools = new(StringComparer.Ordinal)
    {
        "web_search", "web_search_preview", "web_search_2025_08_26", "web_search_preview_2025_03_11",
        "file_search", "code_interpreter", "image_generation", "mcp", "tool_search"
    };

    public static Call ToOllamaChat(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new OpenAiRequestException("request body is required");
        }

        JsonElement root;

        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new OpenAiRequestException($"invalid JSON: {ex.Message}");
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new OpenAiRequestException("request body must be a JSON object");
        }

        var model = Text(root, "model");

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new OpenAiRequestException("model is required", param: "model");
        }

        // Each of these asks for something kept, and nothing is (D2).
        if (Present(root, "previous_response_id"))
        {
            throw new OpenAiRequestException($"previous_response_id is not supported: {NothingKept}", param: "previous_response_id");
        }

        if (Present(root, "conversation"))
        {
            throw new OpenAiRequestException($"conversation is not supported: {NothingKept}", param: "conversation");
        }

        if (Present(root, "prompt"))
        {
            throw new OpenAiRequestException(
                "prompt (a stored prompt template) is not supported: this server keeps no prompts; send instructions and input",
                param: "prompt");
        }

        if (root.TryGetProperty("background", out var background) && background.ValueKind == JsonValueKind.True)
        {
            throw new OpenAiRequestException(
                "background responses are not supported; work that outlives a request goes to /v1/jobs, which runs it as a job you can poll",
                param: "background");
        }

        if (!root.TryGetProperty("input", out var input) || input.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            throw new OpenAiRequestException("input is required", param: "input");
        }

        var messages = new JsonArray();
        var instructions = Text(root, "instructions");

        if (!string.IsNullOrEmpty(instructions))
        {
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = instructions });
        }

        if (input.ValueKind == JsonValueKind.String)
        {
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = input.GetString() });
        }
        else if (input.ValueKind == JsonValueKind.Array)
        {
            var toolNames = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var item in input.EnumerateArray())
            {
                AppendItem(messages, item, toolNames);
            }
        }
        else
        {
            throw new OpenAiRequestException("input must be a string or an array of input items", param: "input");
        }

        if (messages.Count == 0)
        {
            throw new OpenAiRequestException("input must contain at least one message", param: "input");
        }

        var stream = root.TryGetProperty("stream", out var streamElement) && streamElement.ValueKind == JsonValueKind.True;

        var ollama = new JsonObject
        {
            ["model"] = model,
            ["messages"] = messages,
            ["stream"] = stream
        };

        var options = new JsonObject();

        if (root.TryGetProperty("max_output_tokens", out var maxTokens) && maxTokens.ValueKind != JsonValueKind.Null)
        {
            if (maxTokens.ValueKind != JsonValueKind.Number || !maxTokens.TryGetInt32(out var limit) || limit < 1)
            {
                throw new OpenAiRequestException("max_output_tokens must be a positive integer", param: "max_output_tokens");
            }

            options["num_predict"] = limit;
        }

        if (Number(root, "temperature") is { } temperature) options["temperature"] = temperature;
        if (Number(root, "top_p") is { } topP) options["top_p"] = topP;

        if (options.Count > 0)
        {
            ollama["options"] = options;
        }

        var (tools, namespaces, withheld) = Tools(root);
        var choice = ToolChoice(root);

        if (choice is not "none" && tools.Count > 0)
        {
            ollama["tools"] = tools.DeepClone();

            if (choice == "required")
            {
                ollama["tool_choice"] = "required";
            }
            else if (choice is not (null or "auto"))
            {
                ollama["tool_choice"] = new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = choice }
                };
            }
        }

        if (OutputFormat(root) is { } format)
        {
            ollama["format"] = format;
        }

        return new Call(ollama.ToJsonString(JsonOptions), model, stream, Settings(root, instructions), namespaces, withheld);
    }

    /// <summary>The whole answer as one <c>response</c> object.</summary>
    public static string ToResponse(ChatResponse ollama, string id, long createdAt, Call call)
    {
        var output = new JsonArray();

        if (MessagesTranslator.ThinkingOf(ollama.Message) is { Length: > 0 } thought)
        {
            output.Add(ReasoningItem(NewItemId("rs"), thought));
        }

        var calls = MessagesTranslator.ToolCalls(ollama.Message, "call_");
        var text = ollama.Message?.Content ?? string.Empty;

        // A response with neither a call nor text still answered: an empty message says so, where an empty output
        // array reads as one that produced nothing at all.
        if (text.Length > 0 || calls.Count == 0)
        {
            output.Add(MessageItem(NewItemId("msg"), text, "completed"));
        }

        foreach (var toolCall in calls)
        {
            output.Add(FunctionCallItem(NewItemId("fc"), toolCall, "completed", call.Namespaces));
        }

        var cut = calls.Count == 0 && MessagesTranslator.StopReason(ollama, false) == MessagesTranslator.MaxTokens;

        return Envelope(id, createdAt, call.Model, call.Settings, cut ? "incomplete" : "completed", output,
                Usage(ollama.PromptEvalCount, ollama.EvalCount), cut ? Incomplete() : null, null)
            .ToJsonString(JsonOptions);
    }

    /// <summary>
    /// The one object every answer and every stream's bracketing events carry. Built in one place, as dictionaries,
    /// for 57 D1's reason: which keys are present is part of the contract.
    /// </summary>
    internal static JsonObject Envelope(
        string id,
        long createdAt,
        string model,
        JsonObject settings,
        string status,
        JsonArray output,
        JsonObject? usage,
        JsonObject? incomplete,
        JsonObject? error)
    {
        var response = new JsonObject
        {
            ["id"] = id,
            ["object"] = "response",
            ["created_at"] = createdAt,
            ["status"] = status,
            ["background"] = false,
            ["error"] = error,
            ["incomplete_details"] = incomplete,
            ["model"] = model,
            ["output"] = output,
            ["previous_response_id"] = null,
            // D2: the truth about this server, whatever the request asked for.
            ["store"] = false,
            ["truncation"] = "disabled",
            ["usage"] = usage
        };

        foreach (var (key, value) in settings)
        {
            response[key] = value?.DeepClone();
        }

        return response;
    }

    internal static JsonObject Incomplete() => new() { ["reason"] = "max_output_tokens" };

    /// <summary>
    /// Every count the schema requires. A thinking model's reasoning is inside Ollama's <c>eval_count</c> and is
    /// not reported apart from it, so <c>reasoning_tokens</c> is 0 and the output count is the whole of it; nothing
    /// is cached, so <c>cached_tokens</c> is a true 0.
    /// </summary>
    internal static JsonObject Usage(int? promptTokens, int? evalTokens)
    {
        var input = promptTokens ?? 0;
        var output = evalTokens ?? 0;

        return new JsonObject
        {
            ["input_tokens"] = input,
            ["input_tokens_details"] = new JsonObject { ["cached_tokens"] = 0 },
            ["output_tokens"] = output,
            ["output_tokens_details"] = new JsonObject { ["reasoning_tokens"] = 0 },
            ["total_tokens"] = input + output
        };
    }

    internal static JsonObject MessageItem(string id, string text, string status)
        => new()
        {
            ["type"] = "message",
            ["id"] = id,
            ["status"] = status,
            ["role"] = "assistant",
            ["content"] = status == "in_progress" ? new JsonArray() : new JsonArray(TextPart(text))
        };

    internal static JsonObject TextPart(string text)
        => new() { ["type"] = "output_text", ["text"] = text, ["annotations"] = new JsonArray(), ["logprobs"] = new JsonArray() };

    /// <summary>D4: a local model's thinking is raw reasoning, which this API calls <c>reasoning_text</c>; there is no summary.</summary>
    internal static JsonObject ReasoningItem(string id, string? text)
        => new()
        {
            ["type"] = "reasoning",
            ["id"] = id,
            ["summary"] = new JsonArray(),
            ["content"] = text is null
                ? new JsonArray()
                : new JsonArray(new JsonObject { ["type"] = "reasoning_text", ["text"] = text })
        };

    internal static JsonObject FunctionCallItem(
        string id, MessagesTranslator.ToolCall call, string status, IReadOnlyDictionary<string, string> namespaces)
    {
        var item = new JsonObject
        {
            ["type"] = "function_call",
            ["id"] = id,
            ["call_id"] = call.Id,
            ["name"] = call.Name,
            ["arguments"] = status == "in_progress" ? string.Empty : call.InputJson,
            ["status"] = status
        };

        if (namespaces.TryGetValue(call.Name, out var ns))
        {
            item["namespace"] = ns;
        }

        return item;
    }

    private static JsonObject Settings(JsonElement root, string? instructions)
    {
        var tools = root.TryGetProperty("tools", out var toolList) && toolList.ValueKind == JsonValueKind.Array
            ? JsonNode.Parse(toolList.GetRawText())
            : new JsonArray();

        return new JsonObject
        {
            ["instructions"] = string.IsNullOrEmpty(instructions) ? null : instructions,
            ["max_output_tokens"] = Copy(root, "max_output_tokens"),
            ["metadata"] = Copy(root, "metadata") ?? new JsonObject(),
            ["parallel_tool_calls"] = Copy(root, "parallel_tool_calls") ?? true,
            ["reasoning"] = Copy(root, "reasoning") ?? new JsonObject { ["effort"] = null, ["summary"] = null },
            ["temperature"] = Copy(root, "temperature"),
            ["text"] = Copy(root, "text") ?? new JsonObject { ["format"] = new JsonObject { ["type"] = "text" } },
            ["tool_choice"] = Copy(root, "tool_choice") ?? "auto",
            ["tools"] = tools,
            ["top_p"] = Copy(root, "top_p"),
            ["user"] = Copy(root, "user")
        };
    }

    private static JsonNode? Copy(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? JsonNode.Parse(value.GetRawText())
            : null;

    private static void AppendItem(JsonArray messages, JsonElement item, Dictionary<string, string> toolNames)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new OpenAiRequestException("input: each input item must be an object", param: "input");
        }

        var type = Text(item, "type") ?? (item.TryGetProperty("role", out _) ? "message" : null);

        switch (type)
        {
            case "message":
                AppendMessage(messages, item);
                break;

            case "function_call":
                AppendFunctionCall(messages, item, toolNames);
                break;

            case "function_call_output":
                AppendFunctionCallOutput(messages, item, toolNames);
                break;

            // D4: earlier thinking is not something the model said, and a local model cannot read encrypted content.
            case "reasoning":
                break;

            case "item_reference":
                throw new OpenAiRequestException($"input: an item_reference is not supported: {NothingKept}", param: "input");

            default:
                throw new OpenAiRequestException(
                    $"input: an item of type '{type ?? "unknown"}' is not supported; "
                    + "message, function_call, function_call_output and reasoning are",
                    param: "input");
        }
    }

    private static void AppendMessage(JsonArray messages, JsonElement item)
    {
        var role = Text(item, "role") switch
        {
            "user" => "user",
            "assistant" => "assistant",
            // A developer message is the instructions a deployment gives; Ollama's word for that is system.
            "system" or "developer" => "system",
            var other => throw new OpenAiRequestException(
                $"input: role must be 'user', 'assistant', 'system' or 'developer', not '{other ?? "null"}'", param: "input")
        };

        if (!item.TryGetProperty("content", out var content))
        {
            throw new OpenAiRequestException("input: a message needs content", param: "input");
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            messages.Add(new JsonObject { ["role"] = role, ["content"] = content.GetString() });
            return;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            throw new OpenAiRequestException("input: a message's content must be a string or an array of content parts", param: "input");
        }

        var text = new List<string>();
        var images = new JsonArray();

        foreach (var part in content.EnumerateArray())
        {
            var partType = part.ValueKind == JsonValueKind.Object ? Text(part, "type") : null;

            switch (partType)
            {
                case "input_text" or "output_text" or "text":
                    if (Text(part, "text") is { Length: > 0 } piece)
                    {
                        text.Add(piece);
                    }

                    break;

                case "refusal":
                    if (Text(part, "refusal") is { Length: > 0 } refusal)
                    {
                        text.Add(refusal);
                    }

                    break;

                case "input_image":
                    images.Add(Image(part));
                    break;

                case "input_file":
                    throw new OpenAiRequestException(
                        "input: input_file is not supported; extract the text and send it as input_text", param: "input");

                default:
                    throw new OpenAiRequestException(
                        $"input: a content part of type '{partType ?? "unknown"}' is not supported; input_text, output_text and input_image are",
                        param: "input");
            }
        }

        var message = new JsonObject { ["role"] = role, ["content"] = string.Join("\n", text) };

        if (images.Count > 0)
        {
            message["images"] = images;
        }

        messages.Add(message);
    }

    /// <summary>
    /// A call the model made earlier. Ollama carries calls on an assistant message, so consecutive calls — and a call
    /// right after the assistant's own text — join the assistant message before them rather than each making one.
    /// </summary>
    private static void AppendFunctionCall(JsonArray messages, JsonElement item, Dictionary<string, string> toolNames)
    {
        var callId = Text(item, "call_id") ?? Text(item, "id") ?? string.Empty;
        var name = Text(item, "name") ?? string.Empty;
        toolNames[callId] = name;

        JsonNode arguments;

        try
        {
            arguments = Text(item, "arguments") is { Length: > 0 } raw ? JsonNode.Parse(raw) ?? new JsonObject() : new JsonObject();
        }
        catch (JsonException)
        {
            throw new OpenAiRequestException($"input: the arguments of function_call '{callId}' are not JSON", param: "input");
        }

        var call = new JsonObject
        {
            ["id"] = callId,
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments }
        };

        if (messages.Count > 0 && messages[^1] is JsonObject last && (string?)last["role"] == "assistant")
        {
            if (last["tool_calls"] is JsonArray existing)
            {
                existing.Add(call);
            }
            else
            {
                last["tool_calls"] = new JsonArray(call);
            }

            return;
        }

        messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = string.Empty, ["tool_calls"] = new JsonArray(call) });
    }

    private static void AppendFunctionCallOutput(JsonArray messages, JsonElement item, Dictionary<string, string> toolNames)
    {
        var callId = Text(item, "call_id") ?? string.Empty;
        var images = new JsonArray();
        string output;

        if (!item.TryGetProperty("output", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            output = string.Empty;
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            output = value.GetString() ?? string.Empty;
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();

            foreach (var part in value.EnumerateArray())
            {
                switch (part.ValueKind == JsonValueKind.Object ? Text(part, "type") : null)
                {
                    case "input_text" or "output_text" or "text":
                        parts.Add(Text(part, "text") ?? string.Empty);
                        break;

                    case "input_image":
                        images.Add(Image(part));
                        break;

                    case var other:
                        throw new OpenAiRequestException(
                            $"input: a function_call_output part of type '{other ?? "unknown"}' is not supported; input_text and input_image are",
                            param: "input");
                }
            }

            output = string.Join("\n", parts);
        }
        else
        {
            output = value.GetRawText();
        }

        var result = new JsonObject { ["role"] = "tool", ["content"] = output, ["tool_call_id"] = callId };

        if (toolNames.TryGetValue(callId, out var name))
        {
            result["tool_name"] = name;
        }

        messages.Add(result);

        // Ollama's tool message has no pictures; they ride on a user message after it, as 168 does with a tool_result.
        if (images.Count > 0)
        {
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = string.Empty, ["images"] = images });
        }
    }

    /// <summary>A <c>data:</c> URL only, for 29 D2's reason: a hub that fetched a caller's URL would be an SSRF proxy.</summary>
    private static JsonNode Image(JsonElement part)
    {
        if (Text(part, "file_id") is not null)
        {
            throw new OpenAiRequestException(
                "input: an input_image by file_id is not supported; this server keeps no files — send the image as a base64 data: URL",
                param: "input");
        }

        var url = Text(part, "image_url");

        if (string.IsNullOrEmpty(url) || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            throw new OpenAiRequestException(
                "input: input_image.image_url must be a base64 data: URL; this server does not fetch remote images", param: "input");
        }

        var marker = url.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
        var payload = marker < 0 ? string.Empty : url[(marker + ";base64,".Length)..];

        if (payload.Length == 0 || !Convert.TryFromBase64String(payload, new byte[payload.Length], out _))
        {
            throw new OpenAiRequestException("input: input_image.image_url does not carry valid base64 data", param: "input");
        }

        return JsonValue.Create(payload);
    }

    /// <summary>
    /// The functions the model is shown. A <c>namespace</c> tool's functions are shown under their own names — the
    /// model calls <c>spawn_agent</c>, the answer says it was <c>multi_agent_v1</c>'s — and two functions that would
    /// then share a name are refused rather than guessed between.
    /// </summary>
    private static (JsonArray Tools, Dictionary<string, string> Namespaces, List<string> Withheld) Tools(JsonElement root)
    {
        var translated = new JsonArray();
        var namespaces = new Dictionary<string, string>(StringComparer.Ordinal);
        var withheld = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);

        if (!root.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
        {
            return (translated, namespaces, withheld);
        }

        foreach (var tool in tools.EnumerateArray())
        {
            var type = Text(tool, "type");

            if (type == "function")
            {
                AddFunction(translated, names, tool, null);
            }
            else if (type == "namespace")
            {
                var ns = Text(tool, "name") ?? string.Empty;

                if (tool.TryGetProperty("tools", out var inner) && inner.ValueKind == JsonValueKind.Array)
                {
                    foreach (var function in inner.EnumerateArray())
                    {
                        if (Text(function, "type") != "function")
                        {
                            throw new OpenAiRequestException(
                                $"tools: namespace '{ns}' holds a tool of type '{Text(function, "type") ?? "unknown"}'; only functions are supported",
                                param: "tools");
                        }

                        AddFunction(translated, names, function, ns);
                        namespaces[Text(function, "name") ?? string.Empty] = ns;
                    }
                }
            }
            else if (type is not null && HostedTools.Contains(type))
            {
                // D6: it runs at OpenAI and nothing here runs it. Not shown to the model, which is then told nothing
                // false, and named in a header, so the caller can see what this answer could not use.
                if (!withheld.Contains(type))
                {
                    withheld.Add(type);
                }
            }
            else
            {
                throw new OpenAiRequestException(
                    $"tools: the tool type '{type ?? "unknown"}' is not supported; functions and namespaces of functions are",
                    param: "tools");
            }
        }

        return (translated, namespaces, withheld);
    }

    private static void AddFunction(JsonArray translated, HashSet<string> names, JsonElement tool, string? ns)
    {
        var name = Text(tool, "name") ?? string.Empty;

        if (!names.Add(name))
        {
            throw new OpenAiRequestException(
                $"tools: more than one function is named '{name}'{(ns is null ? "" : $" (one in namespace '{ns}')")}; "
                + "the model is shown functions by name, so each name must be unique",
                param: "tools");
        }

        var function = new JsonObject { ["name"] = name };

        if (Text(tool, "description") is { } description)
        {
            function["description"] = description;
        }

        function["parameters"] = tool.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(parameters.GetRawText())
            : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };

        translated.Add(new JsonObject { ["type"] = "function", ["function"] = function });
    }

    /// <summary><c>auto</c>, <c>none</c>, <c>required</c>, a function's name, or null when the request named no choice.</summary>
    private static string? ToolChoice(JsonElement root)
    {
        if (!root.TryGetProperty("tool_choice", out var choice))
        {
            return null;
        }

        if (choice.ValueKind == JsonValueKind.String)
        {
            return choice.GetString();
        }

        if (choice.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var type = Text(choice, "type");

        // Withholding a hosted tool the caller merely offered is honest; answering without one it demanded is not.
        if (type is not null && HostedTools.Contains(type))
        {
            throw new OpenAiRequestException(
                $"tool_choice: the hosted tool '{type}' runs at OpenAI and is not available here", param: "tool_choice");
        }

        return type == "function" ? Text(choice, "name") : null;
    }

    private static JsonNode? OutputFormat(JsonElement root)
    {
        if (!root.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.Object
            || !text.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return Text(format, "type") switch
        {
            "json_schema" when format.TryGetProperty("schema", out var schema) && schema.ValueKind == JsonValueKind.Object
                => JsonNode.Parse(schema.GetRawText()),
            "json_object" => JsonValue.Create("json"),
            _ => null
        };
    }

    private static bool Present(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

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
/// One answer as the Responses API's typed stream (D3). Holds what a stream carries between chunks — the open item,
/// the items so far, the sequence number — and nothing about HTTP: each method returns whole SSE frames a host writes.
/// </summary>
public sealed class ResponsesStream(string id, long createdAt, ResponsesTranslator.Call call)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public const string ContentType = "text/event-stream";

    private readonly JsonArray done = [];
    private bool started;
    private int sequence;

    // The item being written, if any: its kind ("message" | "reasoning"), id, index and text so far.
    private string? openKind;
    private string? openId;
    private int openIndex = -1;
    private readonly System.Text.StringBuilder openText = new();

    public bool Started => started;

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

        if (MessagesTranslator.ThinkingOf(ollama.Message) is { Length: > 0 } thought)
        {
            Open(frames, "reasoning");
            openText.Append(thought);
            frames.Add(Event("response.reasoning_text.delta", new JsonObject
            {
                ["item_id"] = openId,
                ["output_index"] = openIndex,
                ["content_index"] = 0,
                ["delta"] = thought
            }));
        }

        if (ollama.Message?.Content is { Length: > 0 } text)
        {
            Open(frames, "message");
            openText.Append(text);
            frames.Add(Event("response.output_text.delta", new JsonObject
            {
                ["item_id"] = openId,
                ["output_index"] = openIndex,
                ["content_index"] = 0,
                ["delta"] = text,
                ["logprobs"] = new JsonArray()
            }));
        }

        var calls = MessagesTranslator.ToolCalls(ollama.Message, "call_");

        // Ollama sends a call whole, on whichever chunk it lands (27). It goes out whole: one item, one delta.
        foreach (var toolCall in calls)
        {
            Close(frames);

            var itemId = ResponsesTranslator.NewItemId("fc");
            var index = done.Count;

            frames.Add(Event("response.output_item.added", new JsonObject
            {
                ["output_index"] = index,
                ["item"] = ResponsesTranslator.FunctionCallItem(itemId, toolCall, "in_progress", call.Namespaces)
            }));
            frames.Add(Event("response.function_call_arguments.delta", new JsonObject
            {
                ["item_id"] = itemId,
                ["output_index"] = index,
                ["delta"] = toolCall.InputJson
            }));
            frames.Add(Event("response.function_call_arguments.done", new JsonObject
            {
                ["item_id"] = itemId,
                ["output_index"] = index,
                ["name"] = toolCall.Name,
                ["arguments"] = toolCall.InputJson
            }));

            var item = ResponsesTranslator.FunctionCallItem(itemId, toolCall, "completed", call.Namespaces);
            done.Add(item);
            frames.Add(Event("response.output_item.done", new JsonObject { ["output_index"] = index, ["item"] = item.DeepClone() }));
        }

        if (ollama.Done == true)
        {
            // An answer with neither text nor a call still answered (the blocking path's empty message).
            if (openKind != "message" && !HasMessage() && !HasCalls())
            {
                Open(frames, "message");
            }

            Close(frames);

            var cut = !HasCalls() && MessagesTranslator.StopReason(ollama, false) == MessagesTranslator.MaxTokens;
            var response = ResponsesTranslator.Envelope(id, createdAt, call.Model, call.Settings,
                cut ? "incomplete" : "completed", (JsonArray)done.DeepClone(),
                ResponsesTranslator.Usage(ollama.PromptEvalCount, ollama.EvalCount),
                cut ? ResponsesTranslator.Incomplete() : null, null);

            frames.Add(Event(cut ? "response.incomplete" : "response.completed", new JsonObject { ["response"] = response }));
        }

        return frames;
    }

    /// <summary>
    /// The ending of a stream that failed after its first byte: <c>response.failed</c>, carrying the error, so an
    /// answer cut short never reads as one that finished (D3). The items that did finish are on it.
    /// </summary>
    public IReadOnlyList<string> Failed(string message)
    {
        var frames = new List<string>();
        Start(frames);

        var response = ResponsesTranslator.Envelope(id, createdAt, call.Model, call.Settings, "failed", (JsonArray)done.DeepClone(),
            null, null, new JsonObject { ["code"] = "server_error", ["message"] = message });

        frames.Add(Event("response.failed", new JsonObject { ["response"] = response }));
        return frames;
    }

    private bool HasCalls() => done.Any(item => (string?)item?["type"] == "function_call");

    private bool HasMessage() => done.Any(item => (string?)item?["type"] == "message");

    private void Start(List<string> frames)
    {
        if (started)
        {
            return;
        }

        started = true;

        var response = ResponsesTranslator.Envelope(id, createdAt, call.Model, call.Settings, "in_progress", [], null, null, null);
        frames.Add(Event("response.created", new JsonObject { ["response"] = response }));
        frames.Add(Event("response.in_progress", new JsonObject { ["response"] = response.DeepClone() }));
    }

    private void Open(List<string> frames, string kind)
    {
        if (openKind == kind)
        {
            return;
        }

        Close(frames);

        openKind = kind;
        openId = ResponsesTranslator.NewItemId(kind == "message" ? "msg" : "rs");
        openIndex = done.Count;
        openText.Clear();

        frames.Add(Event("response.output_item.added", new JsonObject
        {
            ["output_index"] = openIndex,
            ["item"] = kind == "message"
                ? ResponsesTranslator.MessageItem(openId, string.Empty, "in_progress")
                : ResponsesTranslator.ReasoningItem(openId, null)
        }));

        if (kind == "message")
        {
            frames.Add(Event("response.content_part.added", new JsonObject
            {
                ["item_id"] = openId,
                ["output_index"] = openIndex,
                ["content_index"] = 0,
                ["part"] = ResponsesTranslator.TextPart(string.Empty)
            }));
        }
    }

    private void Close(List<string> frames)
    {
        if (openKind is null)
        {
            return;
        }

        var text = openText.ToString();
        JsonObject item;

        if (openKind == "message")
        {
            frames.Add(Event("response.output_text.done", new JsonObject
            {
                ["item_id"] = openId,
                ["output_index"] = openIndex,
                ["content_index"] = 0,
                ["text"] = text,
                ["logprobs"] = new JsonArray()
            }));
            frames.Add(Event("response.content_part.done", new JsonObject
            {
                ["item_id"] = openId,
                ["output_index"] = openIndex,
                ["content_index"] = 0,
                ["part"] = ResponsesTranslator.TextPart(text)
            }));

            item = ResponsesTranslator.MessageItem(openId!, text, "completed");
        }
        else
        {
            frames.Add(Event("response.reasoning_text.done", new JsonObject
            {
                ["item_id"] = openId,
                ["output_index"] = openIndex,
                ["content_index"] = 0,
                ["text"] = text
            }));

            item = ResponsesTranslator.ReasoningItem(openId!, text);
        }

        done.Add(item);
        frames.Add(Event("response.output_item.done", new JsonObject { ["output_index"] = openIndex, ["item"] = item.DeepClone() }));

        openKind = null;
        openId = null;
        openText.Clear();
    }

    private string Event(string type, JsonObject payload)
    {
        var body = new JsonObject { ["type"] = type, ["sequence_number"] = sequence++ };

        foreach (var (key, value) in payload.ToList())
        {
            payload.Remove(key);
            body[key] = value;
        }

        return $"event: {type}\ndata: {body.ToJsonString(JsonOptions)}\n\n";
    }
}
