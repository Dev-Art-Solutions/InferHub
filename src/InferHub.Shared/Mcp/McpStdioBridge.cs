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
/// picture is being drawn; writes are serialised so lines never interleave.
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

            // InferHub answers JSON (154 D1); another server may answer an SSE stream, whose data lines are the messages.
            if (body.StartsWith("event:", StringComparison.Ordinal) || body.StartsWith("data:", StringComparison.Ordinal))
            {
                foreach (var data in body.Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal)))
                {
                    try
                    {
                        if (JsonNode.Parse(data[5..].Trim()) is { } streamed)
                        {
                            await WriteAsync(streamed);
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }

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
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            await log.WriteLineAsync($"inferhub mcp-stdio: {url} did not answer: {ex.Message}");
            if (id is not null)
            {
                await WriteAsync(McpProtocol.Error(id, -32000, $"{url} did not answer: {ex.Message}"));
            }
        }
    }

    private async Task<(HttpStatusCode Status, string Body)> PostAsync(JsonNode? message, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, message);
        using var response = await http.SendAsync(request, cancellationToken);

        if (response.Headers.TryGetValues(SessionHeader, out var issued) && issued.FirstOrDefault() is { Length: > 0 } session)
        {
            sessionId = session;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (McpJson.Str(McpJson.Get(message, "method")) == "initialize" && response.IsSuccessStatusCode)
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
