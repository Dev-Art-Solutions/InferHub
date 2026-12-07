using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InferHub.Shared.Mcp;

/// <summary>
/// A request a tool makes of its own host's route (165 D1). <paramref name="Pattern"/> is the route as it was mapped
/// (<c>/api/collections/{collection}/search</c>) and <paramref name="RouteValues"/> fills it.
/// </summary>
public sealed record McpSubRequest(
    string Method,
    string Pattern,
    IReadOnlyDictionary<string, string>? RouteValues = null,
    byte[]? Body = null,
    string? ContentType = null);

/// <summary>What the route answered.</summary>
public sealed record McpSubResponse(int Status, string? ContentType, byte[] Body, string? RetryAfter = null)
{
    public bool Ok => Status is >= 200 and < 300;

    public string Text => Encoding.UTF8.GetString(Body);
}

/// <summary>Runs a sub-request on the host that owns it. Each host supplies one (165 D2).</summary>
public delegate Task<McpSubResponse> McpSend(McpSubRequest request, CancellationToken cancellationToken);

/// <summary>Per-host settings a tool reads.</summary>
public sealed record McpToolSettings(long MaxInlineBytes = McpToolSettings.DefaultMaxInlineBytes, McpProgress? Progress = null)
{
    /// <summary>How often a tool that follows a job reads it (166 D2).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    public const long DefaultMaxInlineBytes = 16L * 1024 * 1024;
}

/// <summary>One tool: what <c>tools/list</c> says about it, the permission it needs, and how it runs over a route.</summary>
public sealed record McpToolSpec(
    string Name,
    string Title,
    string Permission,
    string Description,
    JsonObject Schema,
    bool ReadOnly,
    Func<JsonObject, McpSend, McpToolSettings, CancellationToken, Task<JsonObject>> RunAsync)
{
    /// <summary>Runs the tool; a route that answered success with a body that is not the JSON it promised is a tool error.</summary>
    public async Task<JsonObject> InvokeAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            return await RunAsync(arguments, send, settings, cancellationToken);
        }
        catch (JsonException ex)
        {
            return McpJson.Fail($"{Name}: the route's answer was not the JSON it should be ({ex.Message})");
        }
    }

    public JsonObject Describe() => new()
    {
        ["name"] = Name,
        ["title"] = Title,
        ["description"] = Description,
        ["inputSchema"] = Schema.DeepClone(),
        ["annotations"] = new JsonObject
        {
            ["title"] = Title,
            ["readOnlyHint"] = ReadOnly,
            ["destructiveHint"] = false,
            ["openWorldHint"] = false
        }
    };
}

/// <summary>
/// The tools that are thin over a client route both hosts serve with the same shape (phase 165). Each builds the body a
/// client would send and renders what the route answered as MCP content: an image block, an audio block, an embedded
/// video, text. Bytes never go into <c>structuredContent</c> (165 D4), and nothing is kept past the call (rule 7).
/// </summary>
public static class McpServiceTools
{
    /// <summary>The permission names (154 D2); the same strings as the coordinator's <c>Users.Permissions</c>.</summary>
    public const string Models = "models";
    public const string Inference = "inference";

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    /// <summary>The service tools, on both hosts.</summary>
    public static IReadOnlyList<McpToolSpec> Services { get; } =
    [
        new("generate_image", "Generate an image", Inference,
            "Generate pictures from a text prompt with an image model on this InferHub (list_models with capability=image). "
            + "Returns the pictures as images. Large sizes and many steps take a while.",
            McpJson.Schema(new JsonObject
            {
                ["model"] = Prop("string", "An image model name, e.g. sdxl."),
                ["prompt"] = Prop("string", "What to draw."),
                ["negative_prompt"] = Prop("string", "What to keep out of the picture."),
                ["size"] = Prop("string", "WIDTHxHEIGHT, e.g. 1024x1024. The model's default when absent."),
                ["n"] = Prop("integer", "How many pictures (1-4)."),
                ["seed"] = Prop("integer", "A seed, for a repeatable picture.")
            }, "model", "prompt"),
            ReadOnly: true, GenerateImageAsync),
        new("speak", "Speak text", Inference,
            "Turn text into speech with a voice model on this InferHub (list_models with capability=speak). Returns the audio.",
            McpJson.Schema(new JsonObject
            {
                ["model"] = Prop("string", "A speech model name."),
                ["input"] = Prop("string", "The text to speak."),
                ["voice"] = Prop("string", "A voice, where the model has several."),
                ["response_format"] = Prop("string", "wav (default), mp3, opus, flac or pcm, as the model offers."),
                ["speed"] = Prop("number", "0.25 to 4.0.")
            }, "model", "input"),
            ReadOnly: true, SpeakAsync),
        new("transcribe", "Transcribe audio", Inference,
            "Turn recorded speech into text with a transcription model on this InferHub (list_models with capability=transcribe). "
            + "Give the recording as base64.",
            McpJson.Schema(new JsonObject
            {
                ["model"] = Prop("string", "A transcription model name, e.g. whisper-small."),
                ["audio"] = Prop("string", "The recording, base64-encoded (wav, mp3, m4a, ogg, flac, webm)."),
                ["filename"] = Prop("string", "The recording's file name; its extension says the format. Default audio.wav."),
                ["language"] = Prop("string", "The spoken language as ISO-639-1 (en, bg, …), when known."),
                ["prompt"] = Prop("string", "Words to expect: names, terms.")
            }, "model", "audio"),
            ReadOnly: true, TranscribeAsync),
        new("create_video", "Start a video", Inference,
            "Start generating a short video from a prompt with a video model on this InferHub (list_models with capability=video). "
            + "Returns a video id at once; call get_video with it until the video is completed.",
            McpJson.Schema(new JsonObject
            {
                ["model"] = Prop("string", "A video model name."),
                ["prompt"] = Prop("string", "What happens in the video."),
                ["negative_prompt"] = Prop("string", "What to keep out."),
                ["seconds"] = Prop("number", "Length, as the model offers."),
                ["size"] = Prop("string", "WIDTHxHEIGHT, as the model offers."),
                ["seed"] = Prop("integer", "A seed, for a repeatable video.")
            }, "model", "prompt"),
            ReadOnly: true, CreateVideoAsync),
        new("get_video", "Get a video", Inference,
            "A video started with create_video: its status and progress, and the video itself once it is completed.",
            McpJson.Schema(new JsonObject { ["id"] = Prop("string", "The id create_video returned.") }, "id"),
            ReadOnly: true, GetVideoAsync),
        new("list_collections", "List collections", Inference,
            "The document collections on this InferHub you may search.",
            McpJson.Schema(new JsonObject()),
            ReadOnly: true, ListCollectionsAsync),
        new("search_collection", "Search a collection", Inference,
            "Find the passages in a document collection that answer a question (retrieval for RAG). Returns the best passages "
            + "with their scores and where they came from.",
            McpJson.Schema(new JsonObject
            {
                ["collection"] = Prop("string", "A collection name from list_collections."),
                ["query"] = Prop("string", "The question or the words to find."),
                ["k"] = Prop("integer", "How many passages (default 5)."),
                ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("vector", "keyword", "hybrid") },
                ["rerank"] = Prop("boolean", "Reorder the passages with a model, where the operator configured one.")
            }, "collection", "query"),
            ReadOnly: true, SearchCollectionAsync),
        new("rerank", "Rerank passages", Inference,
            "Order passages by how well they answer a query, with a rerank model on this InferHub (list_models with capability=rerank).",
            McpJson.Schema(new JsonObject
            {
                ["model"] = Prop("string", "A rerank model name."),
                ["query"] = Prop("string", "The question."),
                ["documents"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                ["top_n"] = Prop("integer", "Keep only the best n.")
            }, "model", "query", "documents"),
            ReadOnly: true, RerankAsync),
        new("run_tool", "Run a node tool", Inference,
            "Call any tool a node on this InferHub runs, by its capability (list_models shows each model's capabilities). "
            + "input is the tool's own JSON request; the answer is the tool's JSON.",
            McpJson.Schema(new JsonObject
            {
                ["capability"] = Prop("string", "The capability, e.g. score."),
                ["model"] = Prop("string", "A model that has it."),
                ["input"] = new JsonObject { ["type"] = "object", ["description"] = "The tool's request fields, besides model." }
            }, "capability", "model"),
            ReadOnly: false, RunToolAsync)
    ];

    /// <summary>
    /// <c>list_models</c>, <c>chat</c> and <c>embed</c> over <c>/api/tags</c>, <c>/api/chat</c> and <c>/api/embed</c>: a solo
    /// node's versions. The coordinator keeps its own (154 D6).
    /// </summary>
    public static IReadOnlyList<McpToolSpec> RouteModels { get; } =
    [
        new("list_models", "List models", Models,
            "Every model on this InferHub node.",
            McpJson.Schema(new JsonObject()),
            ReadOnly: true, ListModelsAsync),
        new("chat", "Chat with a model", Inference,
            "Send a conversation to a model on this InferHub node and get its reply. Give either messages or prompt.",
            McpJson.Schema(new JsonObject
            {
                ["model"] = Prop("string", "A model name from list_models."),
                ["prompt"] = Prop("string", "One user message. Appended after messages."),
                ["messages"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["role"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("system", "user", "assistant") },
                            ["content"] = new JsonObject { ["type"] = "string" }
                        },
                        ["required"] = new JsonArray("role", "content")
                    }
                },
                ["system"] = Prop("string", "An instruction placed before the conversation."),
                ["temperature"] = Prop("number", null),
                ["max_tokens"] = Prop("integer", "Most tokens to generate.")
            }, "model"),
            ReadOnly: true, ChatAsync),
        new("embed", "Embed text", Inference,
            "Turn text into vectors with an embedding model on this InferHub node.",
            McpJson.Schema(new JsonObject
            {
                ["model"] = Prop("string", null),
                ["input"] = new JsonObject
                {
                    ["anyOf"] = new JsonArray(
                        new JsonObject { ["type"] = "string" },
                        new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } })
                }
            }, "model", "input"),
            ReadOnly: true, EmbedAsync)
    ];

    private static JsonObject Prop(string type, string? description)
    {
        var prop = new JsonObject { ["type"] = type };
        if (description is not null)
        {
            prop["description"] = description;
        }

        return prop;
    }

    private static McpSubRequest Json(string method, string pattern, JsonObject body, IReadOnlyDictionary<string, string>? values = null)
        => new(method, pattern, values, Encoding.UTF8.GetBytes(body.ToJsonString()), "application/json");

    /// <summary>The route's refusal as one sentence: its status, its error message, and when to try again.</summary>
    public static JsonObject RouteFailure(McpSubResponse response)
    {
        string message;
        try
        {
            var node = JsonNode.Parse(response.Body);
            // Both envelopes the routes write: OpenAI's {"error":{"message":…}} and the house's {"error":"…"}.
            var error = (node as JsonObject)?["error"];
            message = McpJson.Str((error as JsonObject)?["message"]) ?? McpJson.Str(error) ?? Clip(response.Text);
        }
        catch (JsonException)
        {
            message = Clip(response.Text);
        }

        return McpJson.Fail($"{response.Status}: {message}" + (response.RetryAfter is { Length: > 0 } retry ? $" (try again in {retry} s)" : ""));
    }

    private static string Clip(string text) => text.Length <= 500 ? text : text[..500] + "…";

    private static void Copy(JsonObject from, JsonObject to, params string[] names)
    {
        foreach (var name in names)
        {
            if (from[name] is { } value)
            {
                to[name] = value.DeepClone();
            }
        }
    }

    private static string? Required(JsonObject arguments, params string[] names)
    {
        var missing = names.Where(n => string.IsNullOrWhiteSpace(McpJson.Str(arguments[n]))).ToArray();
        return missing.Length == 0 ? null : string.Join(" and ", missing) + (missing.Length == 1 ? " is" : " are") + " required";
    }

    private static async Task<JsonObject> GenerateImageAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        if (Required(arguments, "model", "prompt") is { } missing)
        {
            return McpJson.Fail(missing);
        }

        var body = new JsonObject { ["response_format"] = "b64_json" };
        Copy(arguments, body, "model", "prompt", "negative_prompt", "size", "n", "seed");

        // The client asked how far the call is: follow the job the picture is, by its own steps (166 D2).
        if (settings.Progress is not null)
        {
            body.Remove("response_format");
            return await GenerateImageJobAsync(arguments, body, send, settings, cancellationToken);
        }

        var response = await send(Json("POST", "/v1/images/generations", body), cancellationToken);
        if (!response.Ok)
        {
            return RouteFailure(response);
        }

        var answer = JsonNode.Parse(response.Body);
        var blocks = new List<JsonObject>();
        foreach (var item in McpJson.Get(answer, "data") as JsonArray ?? [])
        {
            if (McpJson.Str(McpJson.Get(item, "b64_json")) is { Length: > 0 } data)
            {
                blocks.Add(new JsonObject { ["type"] = "image", ["data"] = data, ["mimeType"] = ImageMediaType(data) });
            }
        }

        var model = McpJson.Str(arguments["model"]);
        var structured = new JsonObject { ["model"] = model, ["images"] = blocks.Count };
        Copy(answer as JsonObject ?? new JsonObject(), structured, "created");
        return McpJson.Ok($"{blocks.Count} image(s) from {model}.", structured, blocks.ToArray());
    }

    /// <summary>
    /// The same picture through the job routes (47 D1: the synchronous route is "submit a job and wait"), so the worker's
    /// steps can be passed on while it renders. A cancel deletes the job, which is the route's own cooperative cancel (47 D3).
    /// </summary>
    private static async Task<JsonObject> GenerateImageJobAsync(JsonObject arguments, JsonObject body, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        var submitted = await send(Json("POST", "/api/images/jobs", body), cancellationToken);
        if (!submitted.Ok)
        {
            return RouteFailure(submitted);
        }

        var job = JsonNode.Parse(submitted.Body);
        if (McpJson.Str(McpJson.Get(job, "id")) is not { Length: > 0 } id)
        {
            return McpJson.Fail("generate_image: the job route answered without a job id");
        }

        var values = new Dictionary<string, string> { ["id"] = id };
        var model = McpJson.Str(arguments["model"]);
        try
        {
            var lastStep = 0;
            await settings.Progress!(0, null, McpJson.Int(McpJson.Get(job, "queuePosition")) is { } place ? $"queued, position {place}" : "queued");

            while (true)
            {
                var state = McpJson.Str(McpJson.Get(job, "state"));
                if (McpJson.Int(McpJson.Get(job, "step")) is { } step && step > lastStep)
                {
                    lastStep = step;
                    var total = McpJson.Int(McpJson.Get(job, "totalSteps"));
                    await settings.Progress(step, total, total is null ? $"step {step}" : $"step {step} of {total}");
                }

                if (state == "succeeded")
                {
                    break;
                }

                if (state is "failed" or "cancelled" or "expired")
                {
                    var why = McpJson.Str(McpJson.Get(job, "error")) ?? McpJson.Str(McpJson.Get(job, "reason")) ?? state;
                    return McpJson.Fail($"generate_image: {state}: {why}");
                }

                await Task.Delay(settings.PollInterval, cancellationToken);
                var read = await send(new McpSubRequest("GET", "/api/images/jobs/{id}", values), cancellationToken);
                if (!read.Ok)
                {
                    return RouteFailure(read);
                }

                job = JsonNode.Parse(read.Body);
            }

            var blocks = new List<JsonObject>();
            foreach (var image in McpJson.Get(job, "images") as JsonArray ?? [])
            {
                var index = McpJson.Int(McpJson.Get(image, "index")) ?? blocks.Count;
                var content = await send(
                    new McpSubRequest("GET", "/api/images/jobs/{id}/content/{index:int}", new Dictionary<string, string> { ["id"] = id, ["index"] = index.ToString() }),
                    cancellationToken);
                if (!content.Ok)
                {
                    return RouteFailure(content);
                }

                var data = Convert.ToBase64String(content.Body);
                blocks.Add(new JsonObject
                {
                    ["type"] = "image",
                    ["data"] = data,
                    ["mimeType"] = content.ContentType?.Split(';')[0].Trim() is { Length: > 0 } type ? type : ImageMediaType(data)
                });
            }

            var structured = new JsonObject { ["model"] = model, ["images"] = blocks.Count };
            return McpJson.Ok($"{blocks.Count} image(s) from {model}.", structured, blocks.ToArray());
        }
        catch (OperationCanceledException)
        {
            // The caller gave up. The job is asked to stop, on a token of its own: the caller's is already cancelled.
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await send(new McpSubRequest("DELETE", "/api/images/jobs/{id}", values), grace.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException)
            {
            }

            throw;
        }
    }

    /// <summary>From the first bytes of the base64, never defaulted blindly (29 D3); a worker's answer is PNG unless it says otherwise.</summary>
    private static string ImageMediaType(string base64) => base64 switch
    {
        _ when base64.StartsWith("/9j/", StringComparison.Ordinal) => "image/jpeg",
        _ when base64.StartsWith("UklGR", StringComparison.Ordinal) => "image/webp",
        _ when base64.StartsWith("R0lGOD", StringComparison.Ordinal) => "image/gif",
        _ => "image/png"
    };

    private static async Task<JsonObject> SpeakAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        if (Required(arguments, "model", "input") is { } missing)
        {
            return McpJson.Fail(missing);
        }

        var body = new JsonObject();
        Copy(arguments, body, "model", "input", "voice", "response_format", "speed");

        var response = await send(Json("POST", "/v1/audio/speech", body), cancellationToken);
        if (!response.Ok)
        {
            return RouteFailure(response);
        }

        var mediaType = (response.ContentType ?? "audio/wav").Split(';')[0].Trim();
        var structured = new JsonObject { ["model"] = McpJson.Str(arguments["model"]), ["mime_type"] = mediaType, ["bytes"] = response.Body.Length };
        return McpJson.Ok(
            $"{response.Body.Length} bytes of {mediaType}.",
            structured,
            new JsonObject { ["type"] = "audio", ["data"] = Convert.ToBase64String(response.Body), ["mimeType"] = mediaType });
    }

    private static async Task<JsonObject> TranscribeAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        if (Required(arguments, "model", "audio") is { } missing)
        {
            return McpJson.Fail(missing);
        }

        byte[] audio;
        try
        {
            audio = Convert.FromBase64String(McpJson.Str(arguments["audio"])!);
        }
        catch (FormatException)
        {
            return McpJson.Fail("audio is not valid base64");
        }

        var filename = McpJson.Str(arguments["filename"]) is { Length: > 0 } given ? Path.GetFileName(given) : "audio.wav";
        var form = new MultipartBody();
        form.Field("model", McpJson.Str(arguments["model"])!);
        form.Field("response_format", "json");
        foreach (var name in new[] { "language", "prompt" })
        {
            if (McpJson.Str(arguments[name]) is { Length: > 0 } value)
            {
                form.Field(name, value);
            }
        }

        form.File("file", filename, audio);

        var response = await send(new McpSubRequest("POST", "/v1/audio/transcriptions", null, form.ToArray(), form.ContentType), cancellationToken);
        if (!response.Ok)
        {
            return RouteFailure(response);
        }

        var text = McpJson.Str(McpJson.Get(JsonNode.Parse(response.Body), "text")) ?? "";
        return McpJson.Ok(text, new JsonObject { ["model"] = McpJson.Str(arguments["model"]), ["text"] = text });
    }

    private static async Task<JsonObject> CreateVideoAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        if (Required(arguments, "model", "prompt") is { } missing)
        {
            return McpJson.Fail(missing);
        }

        var body = new JsonObject();
        Copy(arguments, body, "model", "prompt", "negative_prompt", "seconds", "size", "seed");

        var response = await send(Json("POST", "/v1/videos", body), cancellationToken);
        if (!response.Ok)
        {
            return RouteFailure(response);
        }

        var video = JsonNode.Parse(response.Body) as JsonObject ?? new JsonObject();
        return McpJson.Ok(
            $"Video {McpJson.Str(video["id"])} is {McpJson.Str(video["status"])}. Call get_video with this id until it is completed.",
            video);
    }

    private static async Task<JsonObject> GetVideoAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        if (Required(arguments, "id") is { } missing)
        {
            return McpJson.Fail(missing);
        }

        var id = McpJson.Str(arguments["id"])!;
        var values = new Dictionary<string, string> { ["id"] = id };
        var response = await send(new McpSubRequest("GET", "/v1/videos/{id}", values), cancellationToken);
        if (!response.Ok)
        {
            return RouteFailure(response);
        }

        var video = JsonNode.Parse(response.Body) as JsonObject ?? new JsonObject();
        var status = McpJson.Str(video["status"]);
        if (status != "completed")
        {
            var progress = McpJson.Int(video["progress"]);
            var error = McpJson.Str(McpJson.Get(video["error"], "message"));
            return McpJson.Ok($"Video {id} is {status}" + (progress is { } p ? $", {p}%" : "") + (error is null ? "." : $": {error}"), video);
        }

        var content = await send(new McpSubRequest("GET", "/v1/videos/{id}/content", values), cancellationToken);
        if (!content.Ok)
        {
            return RouteFailure(content);
        }

        var mediaType = (content.ContentType ?? "video/mp4").Split(';')[0].Trim();
        if (content.Body.Length > settings.MaxInlineBytes)
        {
            return McpJson.Ok(
                $"Video {id} is completed, but at {content.Body.Length} bytes it is larger than this server sends inline "
                + $"({settings.MaxInlineBytes}). Fetch it with GET /v1/videos/{id}/content.",
                video);
        }

        video["bytes"] = content.Body.Length;
        return McpJson.Ok(
            $"Video {id} is completed: {content.Body.Length} bytes of {mediaType}.",
            video,
            new JsonObject
            {
                ["type"] = "resource",
                ["resource"] = new JsonObject
                {
                    ["uri"] = $"inferhub://videos/{id}",
                    ["mimeType"] = mediaType,
                    ["blob"] = Convert.ToBase64String(content.Body)
                }
            });
    }

    private static async Task<JsonObject> ListCollectionsAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        var response = await send(new McpSubRequest("GET", "/api/collections"), cancellationToken);
        if (!response.Ok)
        {
            return RouteFailure(response);
        }

        var answer = JsonNode.Parse(response.Body) as JsonObject ?? new JsonObject();
        var names = (answer["collections"] as JsonArray ?? [])
            .Select(c => McpJson.Str(McpJson.Get(c, "name")) ?? McpJson.Str(c))
            .Concat((answer["nodeOwned"] as JsonArray ?? []).Select(McpJson.Str))
            .Where(n => n is not null)
            .ToArray();
        var text = names.Length == 0
            ? "No collections are available to you here."
            : $"{names.Length} collection(s):\n" + string.Join("\n", names.Select(n => "- " + n));
        return McpJson.Ok(text, answer);
    }

    private static async Task<JsonObject> SearchCollectionAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        if (Required(arguments, "collection", "query") is { } missing)
        {
            return McpJson.Fail(missing);
        }

        var body = new JsonObject();
        Copy(arguments, body, "query", "k", "mode", "rerank");
        var collection = McpJson.Str(arguments["collection"])!;

        var response = await send(
            Json("POST", "/api/collections/{collection}/search", body, new Dictionary<string, string> { ["collection"] = collection }),
            cancellationToken);
        if (!response.Ok)
        {
            return RouteFailure(response);
        }

        var answer = JsonNode.Parse(response.Body) as JsonObject ?? new JsonObject();
        var text = new StringBuilder();
        var rank = 0;
        foreach (var hit in answer["hits"] as JsonArray ?? [])
        {
            text.Append('[').Append(++rank).Append("] score ").Append(McpJson.Number(McpJson.Get(hit, "score"))?.ToString("0.###") ?? "?");
            if (McpJson.Str(McpJson.Get(hit, "documentId")) is { } document)
            {
                text.Append(", document ").Append(document);
            }

            if (McpJson.Int(McpJson.Get(hit, "page")) is { } page)
            {
                text.Append(", page ").Append(page);
            }

            text.AppendLine().AppendLine(McpJson.Str(McpJson.Get(hit, "text"))).AppendLine();
        }

        return McpJson.Ok(rank == 0 ? $"Nothing in '{collection}' matched." : text.ToString().TrimEnd(), answer);
    }

    private static async Task<JsonObject> RerankAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        if (Required(arguments, "model", "query") is { } missing || arguments["documents"] is not JsonArray { Count: > 0 })
        {
            return McpJson.Fail("model, query and documents (a non-empty array) are required");
        }

        var body = new JsonObject();
        Copy(arguments, body, "model", "query", "documents", "top_n");

        var response = await send(Json("POST", "/v1/rerank", body), cancellationToken);
        if (!response.Ok)
        {
            return RouteFailure(response);
        }

        var answer = JsonNode.Parse(response.Body) as JsonObject ?? new JsonObject();
        var lines = (answer["results"] as JsonArray ?? [])
            .Select(r => $"- document {McpJson.Int(McpJson.Get(r, "index"))}: {McpJson.Number(McpJson.Get(r, "relevance_score"))?.ToString("0.####")}");
        return McpJson.Ok(string.Join("\n", lines), answer);
    }

    private static async Task<JsonObject> RunToolAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        if (Required(arguments, "capability", "model") is { } missing)
        {
            return McpJson.Fail(missing);
        }

        var body = arguments["input"] is JsonObject input ? (JsonObject)input.DeepClone() : new JsonObject();
        body["model"] = McpJson.Str(arguments["model"]);
        body.Remove("stream");

        var response = await send(
            Json("POST", "/api/tools/{capability}", body, new Dictionary<string, string> { ["capability"] = McpJson.Str(arguments["capability"])! }),
            cancellationToken);
        if (!response.Ok)
        {
            return RouteFailure(response);
        }

        JsonNode? answer;
        try
        {
            answer = JsonNode.Parse(response.Body);
        }
        catch (JsonException)
        {
            return McpJson.Ok($"{response.Body.Length} bytes of {response.ContentType}.", null);
        }

        return McpJson.Ok(answer?.ToJsonString() ?? "null", answer as JsonObject);
    }

    private static async Task<JsonObject> ListModelsAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        var response = await send(new McpSubRequest("GET", "/api/tags"), cancellationToken);
        if (!response.Ok)
        {
            return RouteFailure(response);
        }

        var rows = new JsonArray();
        foreach (var model in McpJson.Get(JsonNode.Parse(response.Body), "models") as JsonArray ?? [])
        {
            if (McpJson.Str(McpJson.Get(model, "name")) is { } name)
            {
                rows.Add(new JsonObject { ["name"] = name, ["size_bytes"] = McpJson.Get(model, "size")?.DeepClone() });
            }
        }

        var text = rows.Count == 0
            ? "No models are available on this node right now."
            : $"{rows.Count} model(s):\n" + string.Join("\n", rows.Select(r => "- " + McpJson.Str(McpJson.Get(r, "name"))));
        return McpJson.Ok(text, new JsonObject { ["models"] = rows });
    }

    private static async Task<JsonObject> ChatAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        if (Required(arguments, "model") is { } missing)
        {
            return McpJson.Fail(missing + " — call list_models for the names");
        }

        var messages = new JsonArray();
        if (McpJson.Str(arguments["system"]) is { Length: > 0 } system)
        {
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = system });
        }

        foreach (var item in arguments["messages"] as JsonArray ?? [])
        {
            var role = McpJson.Str(McpJson.Get(item, "role"));
            var content = McpJson.Str(McpJson.Get(item, "content"));
            if (role is not ("system" or "user" or "assistant") || content is null)
            {
                return McpJson.Fail("each message needs role (system, user or assistant) and content (a string)");
            }

            messages.Add(new JsonObject { ["role"] = role, ["content"] = content });
        }

        if (McpJson.Str(arguments["prompt"]) is { Length: > 0 } prompt)
        {
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = prompt });
        }

        if (!messages.Any(m => McpJson.Str(McpJson.Get(m, "role")) == "user"))
        {
            return McpJson.Fail("give a prompt, or messages with at least one user message");
        }

        var body = new JsonObject { ["model"] = McpJson.Str(arguments["model"]), ["messages"] = messages, ["stream"] = false };
        var options = new JsonObject();
        if (McpJson.Number(arguments["temperature"]) is { } temperature)
        {
            options["temperature"] = temperature;
        }

        if (McpJson.Int(arguments["max_tokens"]) is { } max and > 0)
        {
            options["num_predict"] = max;
        }

        if (options.Count > 0)
        {
            body["options"] = options;
        }

        var response = await send(Json("POST", "/api/chat", body), cancellationToken);
        if (!response.Ok)
        {
            return RouteFailure(response);
        }

        var answer = JsonNode.Parse(response.Body);
        if (McpJson.Str(McpJson.Get(answer, "error")) is { } error)
        {
            return McpJson.Fail(error);
        }

        var text = McpJson.Str(McpJson.Get(McpJson.Get(answer, "message"), "content")) ?? "";
        var structured = new JsonObject { ["model"] = McpJson.Str(arguments["model"]), ["content"] = text };
        if (McpJson.Str(McpJson.Get(McpJson.Get(answer, "message"), "thinking")) is { Length: > 0 } thinking)
        {
            structured["thinking"] = thinking;
        }

        if (McpJson.Get(answer, "prompt_eval_count") is JsonValue promptTokens)
        {
            structured["prompt_tokens"] = promptTokens.DeepClone();
        }

        if (McpJson.Get(answer, "eval_count") is JsonValue completionTokens)
        {
            structured["completion_tokens"] = completionTokens.DeepClone();
        }

        return McpJson.Ok(text, structured);
    }

    private static async Task<JsonObject> EmbedAsync(JsonObject arguments, McpSend send, McpToolSettings settings, CancellationToken cancellationToken)
    {
        if (Required(arguments, "model") is not null || arguments["input"] is null or JsonArray { Count: 0 })
        {
            return McpJson.Fail("model and input are required");
        }

        var body = new JsonObject();
        Copy(arguments, body, "model", "input");
        var response = await send(Json("POST", "/api/embed", body), cancellationToken);
        if (!response.Ok)
        {
            return RouteFailure(response);
        }

        var vectors = McpJson.Get(JsonNode.Parse(response.Body), "embeddings") as JsonArray ?? [];
        var structured = new JsonObject
        {
            ["model"] = McpJson.Str(arguments["model"]),
            ["dimensions"] = vectors.FirstOrDefault() is JsonArray first ? first.Count : 0,
            ["embeddings"] = vectors.DeepClone()
        };
        return McpJson.Ok(structured.ToJsonString(WebJson), structured);
    }

    /// <summary>A <c>multipart/form-data</c> body, written by hand: what a client's form upload is, for a route that reads one.</summary>
    private sealed class MultipartBody
    {
        private readonly string boundary = "inferhub-mcp-" + Guid.NewGuid().ToString("N");
        private readonly MemoryStream body = new();

        public string ContentType => $"multipart/form-data; boundary={boundary}";

        public void Field(string name, string value)
        {
            Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"\r\n\r\n{value}\r\n");
        }

        public void File(string name, string filename, byte[] bytes)
        {
            Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"; filename=\"{filename.Replace("\"", "")}\"\r\n"
                + "Content-Type: application/octet-stream\r\n\r\n");
            body.Write(bytes);
            Write("\r\n");
        }

        public byte[] ToArray()
        {
            Write($"--{boundary}--\r\n");
            return body.ToArray();
        }

        private void Write(string text) => body.Write(Encoding.UTF8.GetBytes(text));
    }
}
