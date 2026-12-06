using InferHub.Shared.Mcp;

namespace InferHub.Node;

/// <summary>
/// Phase 165 D5: <c>mcp-stdio [--url URL] [--key-env NAME]</c> — MCP over standard input and output, forwarded to a hub's or a
/// node's <c>/mcp</c>. For clients that start a command rather than open a URL, such as Claude Desktop's local config. The key is
/// read from an environment variable (<c>INFERHUB_API_KEY</c> by default), never from the command line, where every process on
/// the box can read it.
/// </summary>
public static class McpStdioCommand
{
    public const string Verb = "mcp-stdio";
    public const string DefaultUrl = "http://127.0.0.1:5081/mcp";
    public const string DefaultKeyVariable = "INFERHUB_API_KEY";

    public static bool Handles(string[] args) => args.Length > 0 && args[0] == Verb;

    public static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        var url = DefaultUrl;
        var keyVariable = DefaultKeyVariable;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--url" when i + 1 < args.Length:
                    url = args[++i];
                    break;
                case "--key-env" when i + 1 < args.Length:
                    keyVariable = args[++i];
                    break;
                default:
                    await error.WriteLineAsync($"usage: {Verb} [--url {DefaultUrl}] [--key-env {DefaultKeyVariable}]");
                    return 2;
            }
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            await error.WriteLineAsync($"{Verb}: --url must be an absolute http(s) URL, got '{url}'");
            return 2;
        }

        // Generous: a picture or a long answer is one request; the server's own deadlines end it, not this.
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        var bridge = new McpStdioBridge(http, uri, Environment.GetEnvironmentVariable(keyVariable), output, error);
        return await bridge.RunAsync(input, cancellationToken);
    }
}
