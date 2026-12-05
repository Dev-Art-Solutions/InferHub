using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using InferHub.Node.Backends;
using InferHub.Node.Configuration;
using InferHub.Shared.Contracts;

namespace InferHub.Node.Tools;

/// <summary>
/// Phase 163. A sealed node's tool workers fetch their weights through the coordinator: a Hugging Face endpoint on this
/// node's loopback that answers from the hub's relay, named to the workers as <c>HF_ENDPOINT</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>The workers never see the enrollment secret.</b> They ask the loopback; the loopback asks the relay through a
/// factory client, where <see cref="SealedEgressHandler"/> adds the secret and the certificate proof. Handing the secret
/// to a Python process would undo 41 D3, which clears a worker's environment for exactly that reason.
/// </para>
/// <para>
/// <b>It lives as long as the node, unlike the Ollama registry, so it is not open to everything on the machine:</b> the
/// endpoint's path starts with a random key the workers are given in <c>HF_ENDPOINT</c>, and a request without it is a
/// 404. Plain sockets, as <see cref="LoopbackRegistry"/> (rule 2 keeps Kestrel in <c>LocalApi/</c>).
/// </para>
/// </remarks>
public sealed class SealedHuggingFace(SealedEgress egress, IHttpClientFactory http, ILogger<SealedHuggingFace> logger) : IAsyncDisposable
{
    public const string ClientName = "InferHub.SealedHuggingFace";

    private static readonly string[] ForwardedRequestHeaders = ["Range", "If-Range", "Accept", "Authorization"];

    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Transfer-Encoding", "Content-Length", "Upgrade", "Proxy-Connection", "Trailer"
    };

    private readonly object gate = new();
    private readonly string key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    private readonly CancellationTokenSource stop = new();
    private readonly List<Task> loops = [];
    private readonly List<TcpListener> listeners = [];
    private int port;

    /// <summary>
    /// What a worker is told so its downloads go through the coordinator, or nothing when there is no coordinator (a
    /// sealed node without one refuses <c>Tools:AllowModelDownload</c> at boot). Starts the endpoint on first use.
    /// </summary>
    public IReadOnlyDictionary<string, string> WorkerEnvironment()
    {
        if (!egress.CanRelay)
        {
            return new Dictionary<string, string>();
        }

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HF_ENDPOINT"] = $"http://127.0.0.1:{Start()}/{key}",

            // The node's own HF_HUB_OFFLINE=1 is not inherited (41 D3 clears the environment), and saying so is cheaper
            // than a reader wondering. Xet would ask a storage host the relay does not know (163 D2).
            ["HF_HUB_OFFLINE"] = "0",
            ["TRANSFORMERS_OFFLINE"] = "0",
            ["HF_HUB_DISABLE_XET"] = "1",
            ["HF_HUB_DISABLE_TELEMETRY"] = "1"
        };
    }

    /// <summary>The port, once started; 0 before.</summary>
    internal int Port => Volatile.Read(ref port);

    internal string Key => key;

    internal int Start()
    {
        lock (gate)
        {
            if (port != 0)
            {
                return port;
            }

            var v4 = new TcpListener(IPAddress.Loopback, 0);
            v4.Start();
            listeners.Add(v4);
            port = ((IPEndPoint)v4.LocalEndpoint).Port;
            loops.Add(AcceptAsync(v4));
            logger.LogInformation("Tool workers download through the coordinator (Node:Sealed): a Hugging Face endpoint on 127.0.0.1:{Port}", port);
            return port;
        }
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient socket;

            try
            {
                socket = await listener.AcceptTcpClientAsync(stop.Token);
            }
            catch (Exception) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(socket));
        }
    }

    private async Task ServeAsync(TcpClient socket)
    {
        using (socket)
        {
            try
            {
                await using var stream = socket.GetStream();
                var head = await LoopbackRegistry.ReadHeadAsync(stream, stop.Token);

                if (head is not null)
                {
                    await AnswerAsync(stream, head.Value, stop.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or HttpRequestException)
            {
                logger.LogDebug("Sealed Hugging Face endpoint: {Reason}", ex.Message);
            }
        }
    }

    /// <summary>The relay URL for a worker's request, or null: no key, a path that leaves the relay, or no coordinator.</summary>
    internal Uri? Target(string path)
    {
        var prefix = "/" + key + "/";

        if (!path.StartsWith(prefix, StringComparison.Ordinal)
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(path[1..(key.Length + 1)]), Encoding.ASCII.GetBytes(key))
            || egress.RelayBase(NodeRelay.HuggingFace) is not { } relay)
        {
            return null;
        }

        var rest = path[prefix.Length..];

        // A dot segment would be normalised out of the relay's path (and then the handler adds no secret, but the
        // request would still reach another route of the hub); an encoded one is refused for the same reason.
        if (rest.Split('?', 2)[0].Split('/').Any(segment => segment is "." or ".." || segment.Contains("%2e", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var target = new Uri(relay, rest);
        return target.AbsoluteUri.StartsWith(relay.AbsoluteUri, StringComparison.Ordinal) ? target : null;
    }

    private async Task AnswerAsync(NetworkStream stream, (string Method, string Path, Dictionary<string, string> Headers) request, CancellationToken cancellationToken)
    {
        var (method, path, headers) = request;
        var head = method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);

        if (!head && !method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            await LoopbackRegistry.WriteHeadAsync(stream, 405, "Method Not Allowed", [], 0, cancellationToken);
            return;
        }

        if (Target(path) is not { } target)
        {
            await LoopbackRegistry.WriteHeadAsync(stream, 404, "Not Found", [], 0, cancellationToken);
            return;
        }

        using var forward = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, target);

        foreach (var name in ForwardedRequestHeaders)
        {
            if (headers.TryGetValue(name, out var value))
            {
                forward.Headers.TryAddWithoutValidation(name, value);
            }
        }

        var client = http.CreateClient(ClientName);
        using var answer = await client.SendAsync(forward, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var passed = answer.Headers.Concat(answer.Content.Headers)
            .Where(header => !HopByHop.Contains(header.Key))
            .Select(header => (header.Key, string.Join(", ", header.Value)))
            .ToList();

        // 163 D4: under Relay:Supply:Only the hub's sentence names the admin's fix. huggingface_hub appends X-Error-Message
        // to the exception it raises, but only an error it re-raises reaches the worker: anything else becomes "cannot
        // find the appropriate snapshot folder … check your internet connection". RepoNotFound is re-raised by every
        // version tried (0.36, 1.32, 2.6), and unlike EntryNotFound it writes no ".no_exist" marker into the cache that
        // would outlive the admin's supply. A HEAD has no body to carry the sentence, so it is asked for again.
        if (answer.Headers.TryGetValues(NodeRelay.SupplyHeader, out var supply) && supply.Contains(NodeRelay.NotSupplied))
        {
            var refusal = await RefusalAsync(client, answer, target, head, cancellationToken);
            logger.LogWarning("A tool worker asked for {Path}, and the coordinator does not supply it: {Refusal}", target.AbsolutePath, refusal);
            passed.RemoveAll(header => header.Item1.Equals("Content-Type", StringComparison.OrdinalIgnoreCase));
            passed.Add(("X-Error-Code", "RepoNotFound"));
            passed.Add(("X-Error-Message", refusal.ReplaceLineEndings(" ")));
            await LoopbackRegistry.WriteHeadAsync(stream, 404, "Not Found", passed, 0, cancellationToken);
            return;
        }

        await LoopbackRegistry.WriteHeadAsync(stream, (int)answer.StatusCode, answer.ReasonPhrase ?? "OK", passed, answer.Content.Headers.ContentLength, cancellationToken);

        if (!head)
        {
            await using var body = await answer.Content.ReadAsStreamAsync(cancellationToken);
            await body.CopyToAsync(stream, cancellationToken);
        }
    }

    private static async Task<string> RefusalAsync(HttpClient client, HttpResponseMessage answer, Uri target, bool head, CancellationToken cancellationToken)
    {
        if (!head)
        {
            return await Backends.HuggingFace.HuggingFaceClient.RefusalAsync(answer);
        }

        using var again = await client.GetAsync(target, cancellationToken);
        return await Backends.HuggingFace.HuggingFaceClient.RefusalAsync(again);
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();

        lock (gate)
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }
        }

        try
        {
            await Task.WhenAll(loops);
        }
        catch (Exception)
        {
            // Stopping a listener faults its accept; nothing is waiting on that.
        }

        stop.Dispose();
    }
}
