using System.Text;
using System.Text.Json.Nodes;

namespace InferHub.Coordinator.Community;

/// <summary>
/// Phase 180 D1: where the text is in an Ollama body (rule 6 — the one shape a job has), going out and coming back. What is not text a
/// person wrote — a model name, options, a tool's schema, a picture — is left as it is.
/// </summary>
public static class NameText
{
    /// <summary>Every piece of text a request carries, joined: what the finder reads and what a map is checked against.</summary>
    public static string Of(string kind, string requestJson)
    {
        var text = new StringBuilder();
        Request(kind, requestJson, piece =>
        {
            text.Append(piece).Append('\n');
            return piece;
        });
        return text.ToString();
    }

    /// <summary>The request with each piece of text passed through <paramref name="change"/>. A body that is not a JSON object is returned as it is.</summary>
    public static string Request(string kind, string requestJson, Func<string, string> change)
    {
        if (Parse(requestJson) is not { } body)
        {
            return requestJson;
        }

        if (kind == "generate")
        {
            Field(body, "prompt", change);
            Field(body, "system", change);
            Field(body, "suffix", change);
        }
        else if (body["messages"] is JsonArray messages)
        {
            foreach (var message in messages.OfType<JsonObject>())
            {
                Message(message, change);
            }
        }

        return body.ToJsonString();
    }

    /// <summary>An answer, blocking or one piece of a stream, with each piece of text passed through <paramref name="change"/>.</summary>
    public static string Response(string responseJson, Func<string, string, string> change)
    {
        if (Parse(responseJson) is not { } body)
        {
            return responseJson;
        }

        if (body["message"] is JsonObject message)
        {
            Field(message, "content", text => change("content", text));
            Field(message, "thinking", text => change("thinking", text));
            ToolCalls(message, text => change("tool", text));
        }

        Field(body, "response", text => change("response", text));
        Field(body, "thinking", text => change("thinking", text));
        return body.ToJsonString();
    }

    /// <summary>
    /// The piece of a stream that carries what waited at its end (D4), made from the last piece: the same shape, not done, and no counts.
    /// Null when nothing waited.
    /// </summary>
    public static string? Tail(string doneJson, IReadOnlyDictionary<string, string> waiting)
    {
        if (waiting.Values.All(string.IsNullOrEmpty) || Parse(doneJson) is not { } done)
        {
            return null;
        }

        var piece = new JsonObject { ["model"] = done["model"]?.DeepClone(), ["created_at"] = done["created_at"]?.DeepClone() };

        if (done["message"] is not null || waiting.ContainsKey("content"))
        {
            var message = new JsonObject { ["role"] = "assistant", ["content"] = waiting.GetValueOrDefault("content") ?? "" };

            if (!string.IsNullOrEmpty(waiting.GetValueOrDefault("thinking")))
            {
                message["thinking"] = waiting["thinking"];
            }

            piece["message"] = message;
        }
        else
        {
            piece["response"] = waiting.GetValueOrDefault("response") ?? "";

            if (!string.IsNullOrEmpty(waiting.GetValueOrDefault("thinking")))
            {
                piece["thinking"] = waiting["thinking"];
            }
        }

        piece["done"] = false;
        return piece.ToJsonString();
    }

    private static void Message(JsonObject message, Func<string, string> change)
    {
        Field(message, "content", change);
        Field(message, "thinking", change);
        ToolCalls(message, change);

        // A content given as parts (some clients send it so): each text part.
        if (message["content"] is JsonArray parts)
        {
            foreach (var part in parts.OfType<JsonObject>())
            {
                Field(part, "text", change);
            }
        }
    }

    private static void ToolCalls(JsonObject message, Func<string, string> change)
    {
        if (message["tool_calls"] is not JsonArray calls)
        {
            return;
        }

        foreach (var call in calls.OfType<JsonObject>())
        {
            if (call["function"] is JsonObject function && function["arguments"] is JsonNode arguments)
            {
                function["arguments"] = Strings(arguments, change);
            }
        }
    }

    /// <summary>Every string value of a tool call's arguments, at any depth; the keys are the tool's and stay.</summary>
    private static JsonNode? Strings(JsonNode? node, Func<string, string> change)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToArray())
                {
                    obj[key] = Strings(obj[key], change);
                }

                return obj;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    array[i] = Strings(array[i], change);
                }

                return array;
            case JsonValue value when value.TryGetValue<string>(out var text):
                return JsonValue.Create(change(text));
            default:
                return node;
        }
    }

    private static void Field(JsonObject obj, string name, Func<string, string> change)
    {
        if (obj[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0)
        {
            obj[name] = change(text);
        }
    }

    private static JsonObject? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Phase 180 D4: a stream's answer with the values back, piece by piece. The end of a piece that could still be the start of a placeholder
/// waits for the next one (at most a word), and what waits at the end comes out in one more piece before the last. Piece by piece is
/// one writer at a time (the node's stream), so the lock is for <see cref="Finish"/> racing a late piece, nothing more.
/// </summary>
public sealed class NameStream(NameMap map)
{
    private readonly Dictionary<string, string> waiting = new(StringComparer.Ordinal);
    private readonly object gate = new();

    public string Piece(string responseJson) =>
        NameText.Response(responseJson, (field, text) =>
        {
            if (field == "tool")
            {
                return map.Restore(text); // a call arrives whole
            }

            lock (gate)
            {
                var all = waiting.GetValueOrDefault(field, "") + text;
                var hold = NameMap.Undecided(all);
                waiting[field] = all[(all.Length - hold)..];
                return map.Restore(all[..(all.Length - hold)]);
            }
        });

    /// <summary>
    /// The last piece: what still waited and whatever text the last piece carried go, with their values back, in one piece before it
    /// (null when there is none), and the last piece keeps its counts and loses its text — so the order of the text is the node's.
    /// </summary>
    public (string? Tail, string Done) Finish(string doneJson)
    {
        var rest = new Dictionary<string, string>(StringComparer.Ordinal);

        var done = NameText.Response(doneJson, (field, text) =>
        {
            if (field == "tool")
            {
                return map.Restore(text);
            }

            rest[field] = text;
            return "";
        });

        lock (gate)
        {
            foreach (var (field, text) in waiting)
            {
                rest[field] = text + rest.GetValueOrDefault(field, "");
            }

            waiting.Clear();
        }

        return (NameText.Tail(doneJson, rest.ToDictionary(p => p.Key, p => map.Restore(p.Value), StringComparer.Ordinal)), done);
    }
}
