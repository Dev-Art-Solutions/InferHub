using InferHub.Node;
using InferHub.Node.Backends.ChatGpt;

// Phase 103: `chatgpt login|status|logout|use|pair` runs and exits before any host exists.
if (ChatGptCommands.Handles(args))
{
    return await ChatGptCommands.RunAsync(args, Directory.GetCurrentDirectory(), null, Console.Out, Console.Error);
}

// Phase 165: `mcp-stdio` bridges a stdio MCP client (Claude Desktop) to a hub's or a node's /mcp, and exits with it.
if (InferHub.Node.McpStdioCommand.Handles(args))
{
    return await InferHub.Node.McpStdioCommand.RunAsync(args, Console.In, Console.Out, Console.Error);
}

// Phase 128: `firewall [powershell|nftables] [--no-dns]` prints rules that match a sealed node, from this node's own config.
if (InferHub.Node.Configuration.FirewallCommand.Handles(args))
{
    return InferHub.Node.Configuration.FirewallCommand.Run(args, NodeHostFactory.Create([]).Configuration, Console.Out, Console.Error);
}

// NodeHostFactory picks a web host when solo mode is on and the plain worker host otherwise
// (phase 37). AddInferHubNode is unchanged either way — it takes IHostApplicationBuilder, which
// WebApplicationBuilder also implements.
var builder = NodeHostFactory.Create(args);
builder.AddInferHubNode();
NodeHostFactory.Build(builder).Run();
return 0;
