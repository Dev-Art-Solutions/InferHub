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

    /// <summary>Null when no such tool exists <i>for this caller</i> (154 D4).</summary>
    Task<JsonObject?> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken);

    /// <summary>Opens a session for the agreed version; returns its id, which the host hands to its transport.</summary>
    string StartSession(string protocolVersion);
}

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
    public static async Task<JsonNode?> HandleAsync(JsonNode? message, IMcpHost host, CancellationToken cancellationToken)
    {
        if (message is JsonArray batch)
        {
            var answers = new JsonArray();
            foreach (var item in batch)
            {
                if (await HandleOneAsync(item, host, cancellationToken) is { } answer)
                {
                    answers.Add(answer);
                }
            }

            return answers.Count == 0 ? null : answers;
        }

        return await HandleOneAsync(message, host, cancellationToken);
    }

    /// <summary>One JSON-RPC message. Null for a notification or a client's response.</summary>
    public static async Task<JsonNode?> HandleOneAsync(JsonNode? node, IMcpHost host, CancellationToken cancellationToken)
    {
        if (node is not JsonObject message || McpJson.Str(message["jsonrpc"]) != "2.0")
        {
            return Error(null, -32600, "not a JSON-RPC 2.0 message");
        }

        var id = message["id"]?.DeepClone();
        var method = McpJson.Str(message["method"]);

        if (method is null || id is null)
        {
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

                    var result = await host.CallToolAsync(name, parameters?["arguments"] as JsonObject ?? new JsonObject(), cancellationToken);
                    return result is null ? Error(id, -32602, $"unknown tool '{name}'") : Result(id, result);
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
