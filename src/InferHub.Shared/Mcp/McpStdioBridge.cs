using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InferHub.Shared.Mcp;

/// <summary>
/// Phase 165 D5: MCP's stdio transport on one side, a Streamable HTTP <c>/mcp</c> on the other. A client that can only start
/// a command (Claude Desktop's local config) reaches a hub or a solo node through this. Each line in is one JSON-RPC message
/// POSTed to the URL; each answer goes out as one line. Messages are handled concurrently, because a client may ping while a
/// picture is being drawn; writes are serialised so lines never interleave. Phase 166 D4: an answer that is an SSE stream is
/// passed on event by event, as it arrives, so progress is seen while the tool runs; and a <c>notifications/cancelled</c>
/// aborts the HTTP request of the call it names, which the server sees as a client that left.
/// </summary>
public sealed class McpStdioBridge(HttpClient http, Uri url, string? apiKey, TextWriter output, TextWriter log)
{
    private const string SessionHeader = "Mcp-Session-Id";
    private const string ProtocolHeader = "MCP-Protocol-Version";

    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly SemaphoreSlim sessionLock = new(1, 1);
    private string? sessionId;
    private string? protocolVersion;
    private JsonNode? initialize;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> calls = new(StringComparer.Ordinal);

    public async Task<int> RunAsync(TextReader input, CancellationToken cancellationToken)
    {
        var inFlight = new List<Task>();
        while (await input.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonNode? message;
            try
            {
                message = JsonNode.Parse(line);
            }
            catch (JsonException ex)
            {
                await WriteAsync(McpProtocol.Error(null, -32700, "parse error: " + ex.Message));
                continue;
            }

            // initialize goes first and alone: its answer carries the session every later message needs.
            if (McpJson.Str(McpJson.Get(message, "method")) == "initialize")
            {
                await Task.WhenAll(inFlight);
                inFlight.Clear();
                initialize = message!.DeepClone();
                await ForwardAsync(message, cancellationToken);
                continue;
            }

            // The call this names stops here, by ending its request; the notification still goes on to the server.
            if (McpJson.Str(McpJson.Get(message, "method")) == "notifications/cancelled"
                && McpJson.Get(McpJson.Get(message, "params"), "requestId") is { } cancelled
                && calls.TryGetValue(cancelled.ToJsonString(), out var call))
            {
                try
                {
                    call.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            inFlight.RemoveAll(t => t.IsCompleted);
            inFlight.Add(ForwardAsync(message, cancellationToken));
        }

        await Task.WhenAll(inFlight);
        if (sessionId is not null)
        {
            try
            {
                using var end = Request(HttpMethod.Delete, null);
                using var _ = await http.SendAsync(end, CancellationToken.None);
            }
            catch (HttpRequestException)
            {
            }
        }

        return 0;
    }

    private async Task ForwardAsync(JsonNode? message, CancellationToken cancellationToken)
    {
        var id = McpJson.Get(message, "id")?.DeepClone();
        using var own = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var key = id is not null && McpJson.Get(message, "method") is not null ? id.ToJsonString() : null;
        if (key is not null)
        {
            calls[key] = own;
        }

        var outer = cancellationToken;
        cancellationToken = own.Token;
        try
        {
            var (status, body) = await PostAsync(message, cancellationToken);

            // A hub restarted, or the session idled out: initialize again with what the client first sent, once, then retry.
            if (status == HttpStatusCode.NotFound && sessionId is not null && initialize is not null && McpJson.Str(McpJson.Get(message, "method")) != "initialize")
            {
                await sessionLock.WaitAsync(cancellationToken);
                try
                {
                    sessionId = null;
                    await PostAsync(initialize, cancellationToken);
                    await PostAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, cancellationToken);
                }
                finally
                {
                    sessionLock.Release();
                }

                (status, body) = await PostAsync(message, cancellationToken);
            }

            if (status == HttpStatusCode.Accepted || body.Length == 0)
            {
                return;
            }

            JsonNode? answer;
            try
            {
                answer = JsonNode.Parse(body);
            }
            catch (JsonException)
            {
                answer = null;
            }

            if (answer is JsonObject { } single && (single.ContainsKey("result") || single.ContainsKey("error")) || answer is JsonArray)
            {
                await WriteAsync(answer!);
            }
            else if (id is not null)
            {
                var reason = McpJson.Str(McpJson.Get(answer, "error")) ?? (body.Length > 300 ? body[..300] : body);
                await WriteAsync(McpProtocol.Error(id, -32000, $"{(int)status} from {url}: {reason}"));
            }
        }
        catch (OperationCanceledException) when (own.IsCancellationRequested && !outer.IsCancellationRequested)
        {
            // The client cancelled this call; it expects no answer for it.
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !outer.IsCancellationRequested)
        {
            await log.WriteLineAsync($"inferhub mcp-stdio: {url} did not answer: {ex.Message}");
            if (id is not null)
            {
                await WriteAsync(McpProtocol.Error(id, -32000, $"{url} did not answer: {ex.Message}"));
            }
        }
        finally
        {
            if (key is not null)
            {
                calls.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, own));
            }
        }
    }

    private async Task<(HttpStatusCode Status, string Body)> PostAsync(JsonNode? message, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, message);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (response.Headers.TryGetValues(SessionHeader, out var issued) && issued.FirstOrDefault() is { Length: > 0 } session)
        {
            sessionId = session;
        }

        var initializing = McpJson.Str(McpJson.Get(message, "method")) == "initialize" && response.IsSuccessStatusCode;

        // An SSE answer: each event is one message, written the moment its blank line arrives (166 D4).
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken), Encoding.UTF8);
            var data = new StringBuilder();
            while (true)
            {
                var line = await reader.ReadLineAsync(cancellationToken);
                if (line is { Length: > 0 })
                {
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        data.Append(data.Length > 0 ? "\n" : "").Append(line.AsSpan(5).TrimStart(' '));
                    }

                    continue;
                }

                if (data.Length > 0)
                {
                    try
                    {
                        if (JsonNode.Parse(data.ToString()) is { } streamed)
                        {
                            if (initializing)
                            {
                                protocolVersion = McpJson.Str(McpJson.Get(McpJson.Get(streamed, "result"), "protocolVersion")) ?? protocolVersion;
                            }

                            await WriteAsync(streamed);
                        }
                    }
                    catch (JsonException)
                    {
                    }

                    data.Clear();
                }

                if (line is null)
                {
                    return (response.StatusCode, "");
                }
            }
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (initializing)
        {
            try
            {
                protocolVersion = McpJson.Str(McpJson.Get(McpJson.Get(JsonNode.Parse(body), "result"), "protocolVersion")) ?? protocolVersion;
            }
            catch (JsonException)
            {
            }
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await log.WriteLineAsync($"inferhub mcp-stdio: {url} refused the key (401). Set INFERHUB_API_KEY.");
        }

        return (response.StatusCode, body);
    }

    private HttpRequestMessage Request(HttpMethod method, JsonNode? message)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        if (sessionId is not null)
        {
            request.Headers.Add(SessionHeader, sessionId);
        }

        if (protocolVersion is not null)
        {
            request.Headers.Add(ProtocolHeader, protocolVersion);
        }

        if (message is not null)
        {
            request.Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json");
        }

        return request;
    }

    private async Task WriteAsync(JsonNode answer)
    {
        await writeLock.WaitAsync();
        try
        {
            await output.WriteLineAsync(answer.ToJsonString());
            await output.FlushAsync();
        }
        finally
        {
            writeLock.Release();
        }
    }
}
