using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InferHub.Shared.Mcp;

/// <summary>What <c>initialize</c> says about the server.</summary>
public sealed record McpServerInfo(string Name, string Title, string Version, string Instructions);

/// <summary>
/// One host's side of a JSON-RPC exchange: the tools this caller may see and call, and the session <c>initialize</c> opens.
/// The coordinator and a solo node each adapt their HTTP request to this (165 D2); nothing here knows about HTTP.
/// </summary>
public interface IMcpHost
{
    McpServerInfo Info { get; }

    JsonArray ListTools();

    /// <summary>
    /// Null when no such tool exists <i>for this caller</i> (154 D4). <paramref name="progress"/> is set when the client asked
    /// to be told how far the call is (166 D2); a tool with nothing to measure ignores it.
    /// </summary>
    Task<JsonObject?> CallToolAsync(string name, JsonObject arguments, McpProgress? progress, CancellationToken cancellationToken);

    /// <summary>Opens a session for the agreed version; returns its id, which the host hands to its transport.</summary>
    string StartSession(string protocolVersion);
}

/// <summary>How far a tool call is: a number that only grows, the total when the tool knows one, and a few words.</summary>
public delegate Task McpProgress(double progress, double? total, string? message);

/// <summary>
/// What one transport exchange adds to a message (phase 166): who is calling, the calls in flight a cancel may name
/// (<see cref="McpCalls"/>), and a way to send the client a notification before the answer. A host that leaves
/// <paramref name="Notify"/> null answers with one body, as 154 D1 always did.
/// </summary>
public sealed record McpExchange(string Who = "", McpCalls? Calls = null, Func<JsonObject, Task>? Notify = null, TimeSpan? Heartbeat = null);

/// <summary>
/// The Model Context Protocol's JSON-RPC methods, transport-free (phase 154, moved here in phase 165 so a solo node serves the
/// same envelope the hub does). <c>initialize</c>, <c>ping</c>, <c>tools/list</c>, <c>tools/call</c>; notifications and a
/// client's responses get no answer; a batch (2025-03-26) is answered rather than refused.
/// </summary>
public static class McpProtocol
{
    /// <summary>Newest first; <c>initialize</c> answers the client's version when it is here, else the newest.</summary>
    public static readonly IReadOnlyList<string> ProtocolVersions = ["2025-11-25", "2025-06-18", "2025-03-26"];

    /// <summary>The answer to a message or a batch; null when nothing needs one (the transport says 202).</summary>
    public static async Task<JsonNode?> HandleAsync(JsonNode? message, IMcpHost host, CancellationToken cancellationToken, McpExchange? exchange = null)
    {
        exchange ??= new McpExchange();
        if (message is JsonArray batch)
        {
            var answers = new JsonArray();
            foreach (var item in batch)
            {
                if (await HandleOneAsync(item, host, cancellationToken, exchange with { Notify = null }) is { } answer)
                {
                    answers.Add(answer);
                }
            }

            return answers.Count == 0 ? null : answers;
        }

        return await HandleOneAsync(message, host, cancellationToken, exchange);
    }

    /// <summary>The token a <c>tools/call</c> asks for progress with (a string or a number), or null: the transport reads it to choose a stream (166 D1).</summary>
    public static JsonNode? ProgressTokenOf(JsonNode? message)
        => message is JsonObject single && McpJson.Str(single["method"]) == "tools/call" && single["id"] is not null
           && McpJson.Get(McpJson.Get(single["params"], "_meta"), "progressToken") is JsonValue token
            ? token
            : null;

    /// <summary>One JSON-RPC message. Null for a notification or a client's response.</summary>
    public static async Task<JsonNode?> HandleOneAsync(JsonNode? node, IMcpHost host, CancellationToken cancellationToken, McpExchange? exchange = null)
    {
        exchange ??= new McpExchange();
        if (node is not JsonObject message || McpJson.Str(message["jsonrpc"]) != "2.0")
        {
            return Error(null, -32600, "not a JSON-RPC 2.0 message");
        }

        var id = message["id"]?.DeepClone();
        var method = McpJson.Str(message["method"]);

        if (method is null || id is null)
        {
            // The one notification that does something: the client gave up on a call, so the call stops (166 D3).
            if (method == "notifications/cancelled" && McpJson.Get(message["params"], "requestId") is { } cancelled)
            {
                exchange.Calls?.Cancel(exchange.Who, cancelled);
            }

            return null; // a response to something never sent, or a notification
        }

        var parameters = message["params"] as JsonObject;

        try
        {
            switch (method)
            {
                case "initialize":
                {
                    var asked = McpJson.Str(parameters?["protocolVersion"]);
                    var agreed = asked is not null && ProtocolVersions.Contains(asked) ? asked : ProtocolVersions[0];
                    host.StartSession(agreed);
                    var info = host.Info;
                    return Result(id, new JsonObject
                    {
                        ["protocolVersion"] = agreed,
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                        ["serverInfo"] = new JsonObject { ["name"] = info.Name, ["title"] = info.Title, ["version"] = info.Version },
                        ["instructions"] = info.Instructions
                    });
                }

                case "ping":
                    return Result(id, new JsonObject());

                case "tools/list":
                    return Result(id, new JsonObject { ["tools"] = host.ListTools() });

                case "tools/call":
                {
                    var name = McpJson.Str(parameters?["name"]);
                    if (string.IsNullOrEmpty(name))
                    {
                        return Error(id, -32602, "params.name is required");
                    }

                    return await CallToolAsync(host, exchange, id, name, parameters, cancellationToken);
                }

                default:
                    return Error(id, -32601, $"method '{method}' not found");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException)
        {
            return Error(id, -32602, "invalid params: " + ex.Message);
        }
    }

    /// <summary>
    /// One tool call: registered so a cancel can find it, told to report progress when the client asked and the transport
    /// can carry it, and given the protocol's own heartbeat until the tool reports something itself (166 D2).
    /// </summary>
    private static async Task<JsonNode> CallToolAsync(IMcpHost host, McpExchange exchange, JsonNode id, string name, JsonObject? parameters, CancellationToken cancellationToken)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var registration = exchange.Calls?.Register(exchange.Who, id, call);

        var token = McpJson.Get(parameters?["_meta"], "progressToken") as JsonValue;
        var notify = exchange.Notify;
        McpProgress? progress = null;
        var gate = new SemaphoreSlim(1, 1);
        var last = double.NegativeInfinity;
        var reported = false;

        async Task SendAsync(double value, double? total, string? message, bool fromTool)
        {
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                // The heartbeat stops for good at the tool's first word; a value that does not grow is not sent (the spec's MUST).
                if ((!fromTool && reported) || value <= last)
                {
                    return;
                }

                reported |= fromTool;
                last = value;
                var body = new JsonObject { ["progressToken"] = token!.DeepClone(), ["progress"] = value };
                if (total is { } known)
                {
                    body["total"] = known;
                }

                if (!string.IsNullOrEmpty(message))
                {
                    body["message"] = message;
                }

                await notify!(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/progress", ["params"] = body });
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // The client left mid-call. The call's own token tells the tool; a progress line is not what fails it.
            }
            finally
            {
                gate.Release();
            }
        }

        Task? heartbeat = null;
        using var beating = new CancellationTokenSource();
        if (token is not null && notify is not null)
        {
            progress = (value, total, message) => SendAsync(value, total, message, fromTool: true);
            if (exchange.Heartbeat is { } every && every > TimeSpan.Zero)
            {
                heartbeat = Task.Run(async () =>
                {
                    var started = DateTime.UtcNow;
                    try
                    {
                        while (true)
                        {
                            await Task.Delay(every, beating.Token);
                            var seconds = Math.Max(1, Math.Round((DateTime.UtcNow - started).TotalSeconds));
                            await SendAsync(seconds, null, $"{name}: working, {seconds:0} s", fromTool: false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                });
            }
        }

        try
        {
            var result = await host.CallToolAsync(name, parameters?["arguments"] as JsonObject ?? new JsonObject(), progress, call.Token);
            return result is null ? Error(id, -32602, $"unknown tool '{name}'") : Result(id, result);
        }
        catch (OperationCanceledException) when (call.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return Error(id, RequestCancelled, $"{name} was cancelled by the client");
        }
        finally
        {
            beating.Cancel();
            if (heartbeat is not null)
            {
                await heartbeat;
            }
        }
    }

    /// <summary>What a call the client cancelled is answered with; the spec lets the client ignore it.</summary>
    public const int RequestCancelled = -32800;

    public static JsonObject Result(JsonNode? id, JsonObject result)
        => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    public static JsonObject Error(JsonNode? id, int code, string message)
        => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };
}

/// <summary>The small JSON helpers every tool uses.</summary>
public static class McpJson
{
    public static string? Str(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>A member of an object, or null when the node is anything else — never the indexer's exception.</summary>
    public static JsonNode? Get(JsonNode? node, string key) => (node as JsonObject)?[key];

    public static int? Int(JsonNode? node)
        => node is JsonValue value && (value.TryGetValue<int>(out var n) || (value.TryGetValue<double>(out var d) && d % 1 == 0 && (n = (int)d) == d)) ? n : null;

    public static double? Number(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<double>(out var d) ? d : null;

    public static JsonObject Schema(JsonObject properties, params string[] required)
    {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Length > 0)
        {
            schema["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray());
        }

        return schema;
    }

    /// <summary>A tool that worked: a text block, more blocks if any, and the structured part.</summary>
    public static JsonObject Ok(string text, JsonObject? structured, params JsonObject[] blocks)
    {
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        foreach (var block in blocks)
        {
            content.Add(block);
        }

        var result = new JsonObject { ["content"] = content };
        if (structured is not null)
        {
            result["structuredContent"] = structured;
        }

        return result;
    }

    /// <summary>A tool that ran and failed: in the result, where the model can read it (the spec's tool-error shape).</summary>
    public static JsonObject Fail(string message) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }),
        ["isError"] = true
    };
}

/// <summary>
/// The sessions <c>initialize</c> opened: an id bound to the caller who opened it (a session id is not a credential, and a
/// second caller presenting it gets 404), forgotten after a day idle. In memory: a restarted host answers 404 and the client
/// initializes again, which the spec makes every client handle.
/// </summary>
public sealed class McpSessions(TimeProvider? time = null)
{
    public const int MaxSessions = 10_000;
    private static readonly TimeSpan Idle = TimeSpan.FromDays(1);
    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (string Who, string Version, DateTimeOffset Seen)> sessions = new(StringComparer.Ordinal);

    public int Count => sessions.Count;

    public string Start(string who, string version)
    {
        var now = time.GetUtcNow();
        if (sessions.Count >= MaxSessions)
        {
            foreach (var (id, _) in sessions.OrderBy(s => s.Value.Seen).Take(sessions.Count / 10 + 1).ToArray())
            {
                sessions.TryRemove(id, out _);
            }
        }

        var sessionId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        sessions[sessionId] = (who, version, now);
        return sessionId;
    }

    public bool Touch(string sessionId, string who)
    {
        if (!sessions.TryGetValue(sessionId, out var session) || session.Who != who)
        {
            return false;
        }

        var now = time.GetUtcNow();
        if (now - session.Seen > Idle)
        {
            sessions.TryRemove(sessionId, out _);
            return false;
        }

        sessions[sessionId] = session with { Seen = now };
        return true;
    }

    public bool End(string sessionId, string who)
        => sessionId.Length > 0 && sessions.TryGetValue(sessionId, out var session) && session.Who == who && sessions.TryRemove(sessionId, out _);
}

/// <summary>
/// The tool calls in flight, so a <c>notifications/cancelled</c> can stop the one it names (166 D3). Keyed by who is
/// calling and the request id: an id is not a credential, and another caller naming it finds nothing.
/// </summary>
public sealed class McpCalls
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> calls = new(StringComparer.Ordinal);

    public int Count => calls.Count;

    public IDisposable Register(string who, JsonNode id, CancellationTokenSource call)
    {
        var key = Key(who, id);
        calls[key] = call;
        return new Registration(calls, key, call);
    }

    public bool Cancel(string who, JsonNode id)
    {
        if (!calls.TryGetValue(Key(who, id), out var call))
        {
            return false;
        }

        try
        {
            call.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return false; // it finished as the cancel arrived
        }

        return true;
    }

    private static string Key(string who, JsonNode id) => who + "\n" + id.ToJsonString();

    private sealed class Registration(ConcurrentDictionary<string, CancellationTokenSource> calls, string key, CancellationTokenSource call) : IDisposable
    {
        public void Dispose() => calls.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, call));
    }
}
