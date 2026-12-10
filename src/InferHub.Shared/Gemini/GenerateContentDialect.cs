using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Shared.Ollama;

namespace InferHub.Shared.Gemini;

/// <summary>
/// Google's Gemini API as a <em>client-facing</em> dialect (phase 170): a <c>:generateContent</c> body in, an Ollama chat
/// body out, and the answer back as a <c>GenerateContentResponse</c>. The mirror of <see cref="GeminiTranslator"/>, which
/// speaks the same API upstream, and the fourth door after OpenAI's two and Anthropic's (168, 169).
/// </summary>
/// <remarks>
/// Pure and shared for 37's reason: the hub and a solo node serve these routes, and a <c>finishReason</c> that differs
/// between them is a client that works against one and fails against the other. Nothing here is kept (rule 7).
/// </remarks>
public static class GenerateContentTranslator
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public const string Stop = "STOP";
    public const string MaxTokens = "MAX_TOKENS";

    /// <summary>D1: the API version the Gemini CLI and the older Google SDKs call. <c>v1</c> is served too.</summary>
    public const string PathPrefix = "/v1beta";

    public const string ModelsPath = PathPrefix + "/models";

    /// <summary>
    /// D1: where google-genai 3.x calls by default (its <c>api_version</c> is <c>v1</c> now). The POST methods here are this
    /// dialect's alone; a GET of the list or a model is shared with OpenAI's and answered in Google's shape when the
    /// request carries <see cref="KeyHeader"/>, as 168 answered Anthropic's on <c>anthropic-version</c>.
    /// </summary>
    public const string V1ModelsPath = "/v1/models";

    /// <summary>Where a Google client puts its key. <c>Authorization: Bearer</c> and <c>x-api-key</c> are accepted beside it.</summary>
    public const string KeyHeader = "x-goog-api-key";

    /// <summary>The header naming what the model was not shown (169 D6's, reused: one name for one fact).</summary>
    public const string WithheldHeader = "X-InferHub-Tools-Withheld";

    /// <summary>D6: why a cached content, a file by URI and a kept anything are refused. One sentence for both hosts.</summary>
    public const string NothingKept =
        "this server keeps nothing between requests: no cached contents and no uploaded files; "
        + "send the conversation and any pictures inline with each request";

    /// <summary>D6: why <c>:countTokens</c> is refused and not estimated — 168's reason, in this dialect.</summary>
    public const string NoTokenCount =
        "counting tokens is not supported: this server has no tokenizer for the models it serves; "
        + "the counts of a request are in the usageMetadata of its answer";

    /// <summary>The methods a route can name after the model's colon. Anything else after a colon is part of the name.</summary>
    public static readonly IReadOnlySet<string> Methods = new HashSet<string>(StringComparer.Ordinal)
    {
        "generateContent", "streamGenerateContent", "countTokens", "embedContent", "batchEmbedContents"
    };

    /// <summary>
    /// The hosted tools of this API (D5). They run at Google; offered, the model is not shown them and the answer says so.
    /// </summary>
    private static readonly HashSet<string> HostedTools = new(StringComparer.Ordinal)
    {
        "googleSearch", "googleSearchRetrieval", "codeExecution", "urlContext", "fileSearch", "googleMaps",
        "computerUse", "retrieval", "enterpriseWebSearch", "mcpServers"
    };

    public static string NewResponseId() => Guid.NewGuid().ToString("N")[..22];

    /// <summary>
    /// D1: what follows <c>/v1beta/models/</c> — a model, and the method after its <em>last</em> colon. Ollama's names carry
    /// colons of their own (<c>qwen2.5:0.5b</c>), so a tail that is not a method is part of the name, and a GET of
    /// <c>models/qwen2.5:0.5b</c> reads the model.
    /// </summary>
    public static (string Model, string? Method) SplitPath(string rest)
    {
        rest = Uri.UnescapeDataString(rest ?? string.Empty).Trim('/');
        var colon = rest.LastIndexOf(':');

        if (colon > 0 && Methods.Contains(rest[(colon + 1)..]))
        {
            return (rest[..colon], rest[(colon + 1)..]);
        }

        return (rest, null);
    }

    /// <summary>The request as the mesh runs it, and what the edge needs to answer it.</summary>
    /// <param name="Withheld">The hosted tools the request offered and the model was not shown (D5).</param>
    public sealed record Call(string OllamaJson, string Model, bool Thinking, IReadOnlyList<string> Withheld);

    public static Call ToOllamaChat(string body, string model, bool stream)
    {
        var root = Parse(body);

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new GeminiRequestException("the path names no model", 404);
        }

        if (Has(root, "cachedContent", out var cached) && cached.ValueKind == JsonValueKind.String)
        {
            throw new GeminiRequestException(NothingKept);
        }

        if (!Has(root, "contents", out var contents) || contents.ValueKind != JsonValueKind.Array
            || contents.GetArrayLength() == 0)
        {
            throw new GeminiRequestException("contents is not specified");
        }

        var translated = new JsonArray();

        if (SystemText(root) is { Length: > 0 } system)
        {
            translated.Add(new JsonObject { ["role"] = "system", ["content"] = system });
        }

        foreach (var content in contents.EnumerateArray())
        {
            AppendContent(translated, content);
        }

        var ollama = new JsonObject
        {
            ["model"] = model,
            ["messages"] = translated,
            ["stream"] = stream
        };

        var thinking = false;

        if (Has(root, "generationConfig", out var config) && config.ValueKind == JsonValueKind.Object)
        {
            thinking = ApplyGenerationConfig(ollama, config);
        }

        var withheld = new List<string>();

        if (Tools(root, withheld) is { Count: > 0 } tools)
        {
            ApplyToolConfig(ollama, root, tools);
        }

        return new Call(ollama.ToJsonString(JsonOptions), model, thinking, withheld);
    }

    /// <summary>The whole answer as one <c>GenerateContentResponse</c>.</summary>
    public static string ToResponse(ChatResponse ollama, string id, string model, bool thinking)
    {
        var parts = new JsonArray();

        if (thinking && ThinkingOf(ollama.Message) is { Length: > 0 } thought)
        {
            parts.Add(new JsonObject { ["text"] = thought, ["thought"] = true });
        }

        if (ollama.Message?.Content is { Length: > 0 } text)
        {
            parts.Add(new JsonObject { ["text"] = text });
        }

        foreach (var call in FunctionCalls(ollama.Message))
        {
            parts.Add(call);
        }

        // D3: an answer with nothing in it still carries a part, as Google's own do; a candidate with no parts reads as a
        // refusal to a client that looks for one.
        if (parts.Count == 0)
        {
            parts.Add(new JsonObject { ["text"] = "" });
        }

        return Envelope(parts, id, model, FinishReason(ollama), Usage(ollama.PromptEvalCount, ollama.EvalCount))
            .ToJsonString(JsonOptions);
    }

    internal static JsonObject Envelope(JsonArray parts, string id, string model, string? finishReason, JsonObject? usage)
    {
        var candidate = new JsonObject
        {
            ["content"] = new JsonObject { ["role"] = "model", ["parts"] = parts },
            ["index"] = 0
        };

        if (finishReason is not null)
        {
            candidate["finishReason"] = finishReason;
        }

        var response = new JsonObject { ["candidates"] = new JsonArray(candidate) };

        if (usage is not null)
        {
            response["usageMetadata"] = usage;
        }

        response["modelVersion"] = model;
        response["responseId"] = id;
        return response;
    }

    /// <summary>
    /// <c>MAX_TOKENS</c> when the backend said the limit cut it, <c>STOP</c> otherwise — a function call included: that
    /// is what this API answers for a turn that ends in a call.
    /// </summary>
    internal static string FinishReason(ChatResponse ollama)
        => ollama.AdditionalProperties is { } extras
           && extras.TryGetValue("done_reason", out var reason)
           && reason.ValueKind == JsonValueKind.String
           && string.Equals(reason.GetString(), "length", StringComparison.OrdinalIgnoreCase)
            ? MaxTokens
            : Stop;

    /// <summary>The counts a backend reported. None reported reads zero: the fields are numbers in every SDK.</summary>
    internal static JsonObject Usage(int? promptTokens, int? evalTokens)
    {
        var prompt = promptTokens ?? 0;
        var candidates = evalTokens ?? 0;

        return new JsonObject
        {
            ["promptTokenCount"] = prompt,
            ["candidatesTokenCount"] = candidates,
            ["totalTokenCount"] = prompt + candidates
        };
    }

    internal static string? ThinkingOf(ChatMessage? message)
        => message?.AdditionalProperties is { } extras
           && extras.TryGetValue("thinking", out var thinking)
           && thinking.ValueKind == JsonValueKind.String
            ? thinking.GetString()
            : null;

    /// <summary>
    /// Each call as a <c>functionCall</c> part. The id goes out only when the backend gave one: this API's calls carry no id
    /// unless the server made one, and a client pairs a response to its call by name when there is none.
    /// </summary>
    internal static IReadOnlyList<JsonObject> FunctionCalls(ChatMessage? message)
    {
        if (message?.AdditionalProperties is not { } extras
            || !extras.TryGetValue("tool_calls", out var toolCalls)
            || toolCalls.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var parts = new List<JsonObject>();

        foreach (var call in toolCalls.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object
                || !Has(call, "function", out var function)
                || function.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var functionCall = new JsonObject
            {
                ["name"] = Text(function, "name") ?? string.Empty,
                ["args"] = JsonNode.Parse(ArgumentsJson(function))
            };

            if (Text(call, "id") is { Length: > 0 } id)
            {
                functionCall["id"] = id;
            }

            parts.Add(new JsonObject { ["functionCall"] = functionCall });
        }

        return parts;
    }

    // `args` is an object on this API. Ollama sends one; an OpenAI-shaped upstream behind a node may send a string.
    private static string ArgumentsJson(JsonElement function)
    {
        if (!Has(function, "arguments", out var arguments))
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

    // ---- embeddings (D7) -------------------------------------------------------------------------------------------

    /// <summary>An embed request as the mesh runs it, and how many vectors the answer must carry.</summary>
    public sealed record EmbedCall(string OllamaJson, int Count);

    /// <summary>
    /// <c>:embedContent</c> (one content) or <c>:batchEmbedContents</c> (a list of requests, each naming the model the path
    /// names) as one Ollama embed of every text.
    /// </summary>
    public static EmbedCall ToOllamaEmbed(string body, string model, bool batch)
    {
        var root = Parse(body);
        var inputs = new JsonArray();

        if (batch)
        {
            if (!Has(root, "requests", out var requests) || requests.ValueKind != JsonValueKind.Array
                || requests.GetArrayLength() == 0)
            {
                throw new GeminiRequestException("requests is not specified");
            }

            foreach (var request in requests.EnumerateArray())
            {
                if (Text(request, "model") is { Length: > 0 } named && StripModels(named) != model)
                {
                    throw new GeminiRequestException(
                        $"every request in a batch must name the model of the path, '{model}'; one names '{StripModels(named)}'");
                }

                inputs.Add(EmbedText(request));
            }
        }
        else
        {
            inputs.Add(EmbedText(root));
        }

        return new EmbedCall(
            new JsonObject { ["model"] = model, ["input"] = inputs }.ToJsonString(JsonOptions),
            inputs.Count);
    }

    /// <summary><c>{"embedding":{"values":…}}</c> for one, <c>{"embeddings":[…]}</c> for a batch.</summary>
    public static string ToEmbedResponse(EmbedResponse ollama, bool batch)
    {
        var vectors = ollama.Embeddings
            .Select(vector => (JsonNode)new JsonObject { ["values"] = new JsonArray([.. vector.Select(value => (JsonNode?)value)]) })
            .ToArray();

        return (batch
                ? new JsonObject { ["embeddings"] = new JsonArray(vectors) }
                : new JsonObject { ["embedding"] = vectors[0] })
            .ToJsonString(JsonOptions);
    }

    private static string EmbedText(JsonElement request)
    {
        // D7: a vector of another size is a different model's answer, and truncating one that was not trained for it is a
        // wrong vector that looks right. Refused rather than cut.
        if (Has(request, "outputDimensionality", out var dimensions) && dimensions.ValueKind == JsonValueKind.Number)
        {
            throw new GeminiRequestException(
                "outputDimensionality is not supported: a model here answers at its own size, and a vector cut short "
                + "is only right for a model trained for it");
        }

        if (!Has(request, "content", out var content) || content.ValueKind != JsonValueKind.Object
            || !Has(content, "parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
        {
            throw new GeminiRequestException("content is not specified");
        }

        var text = new List<string>();

        foreach (var part in parts.EnumerateArray())
        {
            if (Text(part, "text") is { } value)
            {
                text.Add(value);
            }
            else
            {
                throw new GeminiRequestException("an embedding is made of text parts; this content carries another kind");
            }
        }

        return string.Join("\n", text);
    }

    // ---- the model list (D8) ---------------------------------------------------------------------------------------

    /// <summary>
    /// The methods a model answers, from the kinds the fleet declares for it. Unknown (an older node that declares
    /// nothing) reads as a language model, which is what every such node held.
    /// </summary>
    public static IReadOnlyList<string> MethodsFor(IReadOnlyList<string>? capabilities)
    {
        var methods = new List<string>();
        var caps = capabilities ?? ["chat"];

        if (caps.Contains("chat", StringComparer.OrdinalIgnoreCase))
        {
            methods.Add("generateContent");
            methods.Add("streamGenerateContent");
        }

        if (caps.Contains("embed", StringComparer.OrdinalIgnoreCase))
        {
            methods.Add("embedContent");
            methods.Add("batchEmbedContents");
        }

        return methods;
    }

    public static JsonObject ToModel(string name, IReadOnlyList<string> methods)
        => new()
        {
            ["name"] = "models/" + name,
            ["version"] = "",
            ["displayName"] = name,
            ["description"] = "",
            ["supportedGenerationMethods"] = new JsonArray([.. methods.Select(method => (JsonNode?)method)])
        };

    /// <summary>One page, every model: the list is the fleet's and short. A model with no method here is left out.</summary>
    public static string ToModelList(IEnumerable<(string Name, IReadOnlyList<string>? Capabilities)> models)
    {
        var list = new JsonArray();

        foreach (var (name, capabilities) in models)
        {
            var methods = MethodsFor(capabilities);

            if (methods.Count > 0)
            {
                list.Add(ToModel(name, methods));
            }
        }

        return new JsonObject { ["models"] = list }.ToJsonString(JsonOptions);
    }

    public static string StripModels(string name)
        => name.StartsWith("models/", StringComparison.Ordinal) ? name["models/".Length..] : name;

    // ---- request pieces ---------------------------------------------------------------------------------------------

    private static JsonElement Parse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new GeminiRequestException("request body is required");
        }

        try
        {
            using var document = JsonDocument.Parse(body);

            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : throw new GeminiRequestException("request body must be a JSON object");
        }
        catch (JsonException ex)
        {
            throw new GeminiRequestException($"Invalid JSON payload received. {ex.Message}");
        }
    }

    private static void AppendContent(JsonArray translated, JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Object)
        {
            throw new GeminiRequestException("contents: each content must be an object");
        }

        // `user` and `model`; the older SDKs send a function's answer under `function`, and a missing role is the user's.
        var role = Text(content, "role") switch
        {
            null or "" or "user" or "function" or "tool" => "user",
            "model" => "assistant",
            var other => throw new GeminiRequestException($"contents: role must be 'user' or 'model', not '{other}'")
        };

        if (!Has(content, "parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
        {
            throw new GeminiRequestException("contents: a content needs parts");
        }

        var text = new List<string>();
        var images = new JsonArray();
        var calls = new JsonArray();

        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
            {
                throw new GeminiRequestException("contents: each part must be an object");
            }

            if (Has(part, "thought", out var thought) && thought.ValueKind == JsonValueKind.True)
            {
                // A model's earlier thinking is not text it said (168 D5's reading).
                continue;
            }

            if (Text(part, "text") is { } value)
            {
                if (value.Length > 0)
                {
                    text.Add(value);
                }

                continue;
            }

            if (Has(part, "inlineData", out var inline))
            {
                images.Add(Image(inline));
                continue;
            }

            if (Has(part, "functionCall", out var call) && role == "assistant")
            {
                var name = Text(call, "name") ?? string.Empty;
                var item = new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = name,
                        ["arguments"] = Has(call, "args", out var args) && args.ValueKind == JsonValueKind.Object
                            ? JsonNode.Parse(args.GetRawText())
                            : new JsonObject()
                    }
                };

                if (Text(call, "id") is { Length: > 0 } id)
                {
                    item["id"] = id;
                }

                calls.Add(item);
                continue;
            }

            if (Has(part, "functionResponse", out var response) && role == "user")
            {
                AppendFunctionResponse(translated, response);
                continue;
            }

            if (Has(part, "fileData", out _))
            {
                throw new GeminiRequestException("contents: a fileData part is not supported; " + NothingKept);
            }

            throw new GeminiRequestException(
                $"contents: a part of kind '{string.Join(",", part.EnumerateObject().Select(p => p.Name))}' in a "
                + $"{(role == "assistant" ? "model" : "user")} content is not supported; text, inlineData (pictures), "
                + "functionCall and functionResponse are");
        }

        if (text.Count == 0 && images.Count == 0 && calls.Count == 0)
        {
            return;
        }

        var message = new JsonObject { ["role"] = role, ["content"] = string.Join("\n", text) };

        if (images.Count > 0)
        {
            message["images"] = images;
        }

        if (calls.Count > 0)
        {
            message["tool_calls"] = calls;
        }

        translated.Add(message);
    }

    /// <summary>
    /// A function's answer as Ollama's tool message. <c>response</c> is an object here and a string there: the object goes
    /// across as written, so the model reads every field the client sent.
    /// </summary>
    private static void AppendFunctionResponse(JsonArray translated, JsonElement response)
    {
        var result = new JsonObject
        {
            ["role"] = "tool",
            ["content"] = Has(response, "response", out var body) ? body.GetRawText() : "{}",
            ["tool_name"] = Text(response, "name") ?? string.Empty
        };

        if (Text(response, "id") is { Length: > 0 } id)
        {
            result["tool_call_id"] = id;
        }

        translated.Add(result);
    }

    /// <summary>Pictures only, inline only, for 29 D2's reason: a hub that fetched a caller's URL would be an SSRF proxy.</summary>
    private static JsonNode Image(JsonElement inline)
    {
        var mime = Text(inline, "mimeType") ?? string.Empty;

        if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            throw new GeminiRequestException(
                $"contents: inline data of type '{mime}' is not supported; pictures (image/*) are");
        }

        var data = Text(inline, "data");

        if (string.IsNullOrEmpty(data) || !Convert.TryFromBase64String(data, new byte[data.Length], out _))
        {
            throw new GeminiRequestException("contents: an inlineData part does not carry valid base64 data");
        }

        return JsonValue.Create(data);
    }

    private static string? SystemText(JsonElement root)
    {
        if (!Has(root, "systemInstruction", out var system))
        {
            return null;
        }

        if (system.ValueKind == JsonValueKind.String)
        {
            return system.GetString();
        }

        if (system.ValueKind != JsonValueKind.Object || !Has(system, "parts", out var parts)
            || parts.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return string.Join("\n\n", parts.EnumerateArray()
            .Select(part => Text(part, "text"))
            .Where(text => !string.IsNullOrEmpty(text)));
    }

    /// <returns>Whether the answer carries the model's thinking (D4).</returns>
    private static bool ApplyGenerationConfig(JsonObject ollama, JsonElement config)
    {
        if (Has(config, "candidateCount", out var count) && count.TryGetInt32(out var n) && n > 1)
        {
            throw new GeminiRequestException("candidateCount above 1 is not supported: a model here answers once per request");
        }

        if (Has(config, "responseModalities", out var modalities) && modalities.ValueKind == JsonValueKind.Array
            && modalities.EnumerateArray().Any(m => !string.Equals(m.GetString(), "TEXT", StringComparison.OrdinalIgnoreCase)))
        {
            throw new GeminiRequestException(
                "responseModalities other than TEXT are not supported on this route; pictures and speech have their own");
        }

        if (Has(config, "responseLogprobs", out var logprobs) && logprobs.ValueKind == JsonValueKind.True)
        {
            throw new GeminiRequestException("responseLogprobs is not supported: the backends here do not report them");
        }

        var options = new JsonObject();

        if (Number(config, "temperature") is { } temperature) options["temperature"] = temperature;
        if (Number(config, "topP") is { } topP) options["top_p"] = topP;
        if (Has(config, "topK", out var topK) && topK.ValueKind == JsonValueKind.Number) options["top_k"] = (int)topK.GetDouble();
        if (Has(config, "seed", out var seed) && seed.TryGetInt32(out var s)) options["seed"] = s;
        if (Number(config, "presencePenalty") is { } presence) options["presence_penalty"] = presence;
        if (Number(config, "frequencyPenalty") is { } frequency) options["frequency_penalty"] = frequency;
        if (Has(config, "maxOutputTokens", out var max) && max.TryGetInt32(out var limit) && limit > 0) options["num_predict"] = limit;

        if (Has(config, "stopSequences", out var stops) && stops.ValueKind == JsonValueKind.Array && stops.GetArrayLength() > 0)
        {
            options["stop"] = JsonNode.Parse(stops.GetRawText());
        }

        if (options.Count > 0)
        {
            ollama["options"] = options;
        }

        var mime = Text(config, "responseMimeType");

        if (Has(config, "responseJsonSchema", out var jsonSchema) && jsonSchema.ValueKind == JsonValueKind.Object)
        {
            ollama["format"] = JsonNode.Parse(jsonSchema.GetRawText());
        }
        else if (Has(config, "responseSchema", out var schema) && schema.ValueKind == JsonValueKind.Object)
        {
            ollama["format"] = ToJsonSchema(schema);
        }
        else if (string.Equals(mime, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            ollama["format"] = "json";
        }

        if (mime is not (null or "" or "text/plain" or "application/json"))
        {
            throw new GeminiRequestException(
                $"responseMimeType '{mime}' is not supported; text/plain and application/json are");
        }

        return Has(config, "thinkingConfig", out var thinking)
               && thinking.ValueKind == JsonValueKind.Object
               && Has(thinking, "includeThoughts", out var include)
               && include.ValueKind == JsonValueKind.True;
    }

    /// <summary>
    /// D5: this API's schema is OpenAPI's subset — <c>"type": "OBJECT"</c>, <c>nullable</c> — and Ollama's is JSON Schema.
    /// Types go lowercase, <c>nullable</c> becomes a <c>null</c> in the type, and <c>propertyOrdering</c> (a hint for
    /// Google's decoder) is left behind; everything else crosses as written.
    /// </summary>
    internal static JsonNode ToJsonSchema(JsonElement schema)
    {
        if (schema.ValueKind == JsonValueKind.Array)
        {
            return new JsonArray([.. schema.EnumerateArray().Select(item => (JsonNode?)ToJsonSchema(item))]);
        }

        if (schema.ValueKind != JsonValueKind.Object)
        {
            return JsonNode.Parse(schema.GetRawText())!;
        }

        var converted = new JsonObject();
        var nullable = Has(schema, "nullable", out var n) && n.ValueKind == JsonValueKind.True;

        foreach (var property in schema.EnumerateObject())
        {
            // A schema's own keywords may come snake_cased like every other field; a property's name is the caller's.
            switch (Camel(property.Name))
            {
                case "nullable" or "propertyOrdering":
                    break;

                case "type" when property.Value.ValueKind == JsonValueKind.String:
                    var type = property.Value.GetString()!.ToLowerInvariant();
                    converted["type"] = nullable ? new JsonArray(type, "null") : type;
                    break;

                case "properties" when property.Value.ValueKind == JsonValueKind.Object:
                    var properties = new JsonObject();

                    foreach (var child in property.Value.EnumerateObject())
                    {
                        properties[child.Name] = ToJsonSchema(child.Value);
                    }

                    converted["properties"] = properties;
                    break;

                case "items" or "anyOf":
                    converted[Camel(property.Name)] = ToJsonSchema(property.Value);
                    break;

                case "minItems" or "maxItems" or "minLength" or "maxLength" or "minProperties" or "maxProperties":
                    converted[Camel(property.Name)] = JsonNode.Parse(property.Value.GetRawText());
                    break;

                default:
                    converted[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                    break;
            }
        }

        return converted;
    }

    private static JsonArray? Tools(JsonElement root, List<string> withheld)
    {
        if (!Has(root, "tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var translated = new JsonArray();

        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var entry in tool.EnumerateObject())
            {
                var kind = Camel(entry.Name);

                if (kind == "functionDeclarations")
                {
                    foreach (var declaration in entry.Value.EnumerateArray())
                    {
                        translated.Add(Function(declaration));
                    }
                }
                else if (HostedTools.Contains(kind))
                {
                    // D5: Google runs these. Offered, the model is not told of a tool nobody here runs, and the answer says
                    // what it could not use (169 D6).
                    if (!withheld.Contains(kind))
                    {
                        withheld.Add(kind);
                    }
                }
                else
                {
                    throw new GeminiRequestException($"tools: '{entry.Name}' is not supported; functionDeclarations are");
                }
            }
        }

        return translated;
    }

    private static JsonObject Function(JsonElement declaration)
    {
        var function = new JsonObject { ["name"] = Text(declaration, "name") ?? string.Empty };

        if (Text(declaration, "description") is { } description)
        {
            function["description"] = description;
        }

        function["parameters"] =
            Has(declaration, "parametersJsonSchema", out var json) && json.ValueKind == JsonValueKind.Object
                ? JsonNode.Parse(json.GetRawText())
                : Has(declaration, "parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object
                    ? ToJsonSchema(parameters)
                    : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };

        return new JsonObject { ["type"] = "function", ["function"] = function };
    }

    /// <summary>
    /// <c>AUTO</c> (and <c>VALIDATED</c>) leave the model free; <c>NONE</c> shows it no functions; <c>ANY</c> requires a
    /// call, of the one function named when <c>allowedFunctionNames</c> names one, and among the named ones otherwise.
    /// </summary>
    private static void ApplyToolConfig(JsonObject ollama, JsonElement root, JsonArray tools)
    {
        var mode = "AUTO";
        string[] allowed = [];

        if (Has(root, "toolConfig", out var toolConfig) && toolConfig.ValueKind == JsonValueKind.Object
            && Has(toolConfig, "functionCallingConfig", out var calling) && calling.ValueKind == JsonValueKind.Object)
        {
            mode = (Text(calling, "mode") ?? "AUTO").ToUpperInvariant();

            if (Has(calling, "allowedFunctionNames", out var names) && names.ValueKind == JsonValueKind.Array)
            {
                allowed = [.. names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!)];
            }
        }

        if (mode == "NONE")
        {
            return;
        }

        if (mode == "ANY" && allowed.Length > 0)
        {
            var kept = new JsonArray();

            foreach (var tool in tools.ToArray())
            {
                tools.Remove(tool);

                if (allowed.Contains(tool!["function"]!["name"]!.GetValue<string>(), StringComparer.Ordinal))
                {
                    kept.Add(tool);
                }
            }

            if (kept.Count == 0)
            {
                throw new GeminiRequestException("toolConfig: allowedFunctionNames names no declared function");
            }

            tools = kept;
        }

        ollama["tools"] = tools;

        if (mode == "ANY")
        {
            ollama["tool_choice"] = allowed.Length == 1
                ? new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = allowed[0] } }
                : "required";
        }
    }

    internal static string? Text(JsonElement element, string name)
        => Has(element, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Number(JsonElement element, string name)
        => Has(element, name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    /// <summary>
    /// D1: a field by its JSON name or its proto name. Google's endpoint parses proto3 JSON, which takes both
    /// <c>mimeType</c> and <c>mime_type</c>, and google-genai 3.x sends some of each (<c>inline_data.mime_type</c> inside a
    /// part it otherwise camel-cases). Reading only one spelling refused a picture the SDK sent correctly.
    /// </summary>
    internal static bool Has(JsonElement element, string name, out JsonElement value)
    {
        value = default;

        return element.ValueKind == JsonValueKind.Object
               && (element.TryGetProperty(name, out value)
                   || (Snake(name) is var snake && snake != name && element.TryGetProperty(snake, out value)));
    }

    private static string Snake(string camel)
    {
        var builder = new System.Text.StringBuilder(camel.Length + 4);

        foreach (var c in camel)
        {
            if (char.IsUpper(c))
            {
                builder.Append('_').Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    internal static string Camel(string name)
    {
        if (!name.Contains('_'))
        {
            return name;
        }

        var parts = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return parts[0] + string.Concat(parts.Skip(1).Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
    }
}

/// <summary>
/// One answer as this API's stream: each piece a whole <c>GenerateContentResponse</c>, framed as server-sent events when
/// the request said <c>alt=sse</c> (every Google SDK does) and as the elements of one JSON array when it did not — what
/// Google's own endpoint does with each. Holds what a stream carries between chunks and nothing about HTTP.
/// </summary>
public sealed class GenerateContentStream(string id, string model, bool thinking, bool sse)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private bool started;

    public string ContentType => sse ? "text/event-stream" : "application/json";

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

        var parts = new JsonArray();

        if (thinking && GenerateContentTranslator.ThinkingOf(ollama.Message) is { Length: > 0 } thought)
        {
            parts.Add(new JsonObject { ["text"] = thought, ["thought"] = true });
        }

        if (ollama.Message?.Content is { Length: > 0 } text)
        {
            parts.Add(new JsonObject { ["text"] = text });
        }

        // Ollama sends a call whole, on whichever chunk it lands (27). It goes out whole, in one piece.
        foreach (var call in GenerateContentTranslator.FunctionCalls(ollama.Message))
        {
            parts.Add(call);
        }

        var done = ollama.Done == true;

        if (parts.Count == 0 && !done)
        {
            return [];
        }

        if (parts.Count == 0)
        {
            parts.Add(new JsonObject { ["text"] = "" });
        }

        var piece = GenerateContentTranslator.Envelope(
            parts,
            id,
            model,
            done ? GenerateContentTranslator.FinishReason(ollama) : null,
            done ? GenerateContentTranslator.Usage(ollama.PromptEvalCount, ollama.EvalCount) : null);

        var frames = new List<string> { Frame(piece.ToJsonString(JsonOptions)) };

        if (done && !sse)
        {
            frames.Add("]");
        }

        return frames;
    }

    /// <summary>
    /// The ending of a stream that failed after its first byte: a piece that is Google's error envelope, which the SDKs
    /// raise on (they look for exactly <c>{"error":</c>). An answer cut short must not read as one that finished (168 D4).
    /// </summary>
    public IReadOnlyList<string> Fail(string message, int status)
    {
        var frames = new List<string> { Frame(GoogleErrors.Envelope(message, status)) };

        if (!sse)
        {
            frames.Add("]");
        }

        return frames;
    }

    private string Frame(string json)
    {
        if (sse)
        {
            return $"data: {json}\r\n\r\n";
        }

        var frame = (started ? ",\r\n" : "[") + json;
        started = true;
        return frame;
    }
}

/// <summary>Google's error envelope, written: <c>{"error":{"code":…,"message":…,"status":…}}</c>.</summary>
public static class GoogleErrors
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string Envelope(string message, int status)
        => new JsonObject
        {
            ["error"] = new JsonObject { ["code"] = status, ["message"] = message, ["status"] = StatusFor(status) }
        }.ToJsonString(JsonOptions);

    /// <summary>The canonical names the SDKs and the Gemini CLI read beside the number (64 D9's other half).</summary>
    public static string StatusFor(int status) => status switch
    {
        400 or 413 => "INVALID_ARGUMENT",
        401 => "UNAUTHENTICATED",
        402 or 424 => "FAILED_PRECONDITION",
        403 => "PERMISSION_DENIED",
        404 => "NOT_FOUND",
        409 => "ABORTED",
        429 => "RESOURCE_EXHAUSTED",
        499 => "CANCELLED",
        501 => "UNIMPLEMENTED",
        503 => "UNAVAILABLE",
        504 => "DEADLINE_EXCEEDED",
        _ => "INTERNAL"
    };
}

/// <summary>A request this dialect refuses, with the status it is refused with.</summary>
public sealed class GeminiRequestException(string message, int statusCode = 400) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
