slug: inferhub-3-126-every-service-as-an-mcp-tool
title: InferHub 3.126: pictures, speech, video and search as tools for Claude and ChatGPT
id: 6b1564768bfc18a89d48c570 (created 2026-12-06)

<p>MCP, the Model Context Protocol, is how assistants such as Claude and ChatGPT reach outside services: a server offers tools, and the assistant calls them during a conversation. Since version 3.107 an InferHub coordinator has been an MCP server. Its tools covered only text: list the models, chat with one, turn text into vectors, and look at the machines.</p>

<p>A coordinator also draws pictures, speaks, turns speech into text, renders video and searches document collections, but until now only for programs that called its web API directly. An assistant attached to it could not ask for any of that. A node running on its own, without a coordinator, had no MCP at all.</p>

<h2>What changed</h2>
<ul>
<li><strong>Eleven new tools on the coordinator.</strong> <code>generate_image</code> returns a picture. <code>speak</code> returns audio, and <code>transcribe</code> turns a recording into text. <code>create_video</code> starts a clip and <code>get_video</code> follows it until it is ready. <code>list_collections</code>, <code>search_collection</code> and <code>rerank</code> give an assistant the retrieval step of RAG: which document collections you may use, the passages that best match a question, and a better order for them. <code>run_tool</code> reaches any other tool a node runs.</li>
<li><strong>Each tool runs the same code as the web API.</strong> When an assistant calls <code>generate_image</code>, the coordinator runs its own picture route inside the same process, as the same person, with the same limits, the same collections and the same log line. So a picture through MCP is the picture the web API would draw. When the route refuses, for example because every card is busy, the assistant gets the reason and when to try again.</li>
<li><strong>A node on its own is an MCP server too.</strong> It offers its own models and services as the same tools, protected by the same key as the rest of its local API. It has no sign-in page, so it is for an assistant on the same machine or network. For claude.ai and ChatGPT connectors, which sign in over the internet, use a coordinator.</li>
<li><strong>A bridge for assistants that start a program.</strong> Claude Desktop's local configuration starts a command and talks to it over its standard input and output. The node program now has an <code>mcp-stdio</code> command that passes those messages on to a node or a coordinator. The key is read from an environment variable, so it never shows in a list of running programs.</li>
</ul>

<p>The JSON for Claude Desktop, with the node installed as a Windows service:</p>
<pre><code>{ "mcpServers": { "inferhub": {
    "command": "C:\\Program Files\\InferHub Node\\InferHub.Node.Service.exe",
    "args": ["mcp-stdio", "--url", "http://127.0.0.1:5081/mcp"],
    "env": { "INFERHUB_API_KEY": "your key" } } } }</code></pre>

<h2>Checked</h2>
<ul>
<li>A coordinator, a node with a Bulgarian voice, Whisper and a language model, and a second node on its own with a small document collection, all on one Windows machine. On both servers a Bulgarian sentence went out through <code>speak</code> and came back as text through <code>transcribe</code>, and <code>chat</code> answered.</li>
<li>On the node on its own, a document was added and <code>search_collection</code> returned the passage that answers the question.</li>
<li>Claude Code was attached to the coordinator directly and to the node through the <code>mcp-stdio</code> bridge. In both cases it called the tools and answered from what they returned.</li>
<li>Automated tests compare a picture, a voice and a transcript through MCP with what the web API returns for the same request, byte for byte, on a coordinator and on a node.</li>
</ul>

<h2>What we have not shown</h2>
<ul>
<li>OpenAI's API and ChatGPT were not tried with the new tools. Both need the server at a public https address, and this check had none.</li>
<li>Pictures and video were tested with InferHub's test program, not with a real picture model on a graphics card.</li>
<li>In a group of coordinators, a tool runs on the coordinator the assistant called. It does not reach a service that only another coordinator in the group offers.</li>
<li>Adding documents to a collection is not a tool. It stays an upload over the web API.</li>
</ul>

<p>The release notes are on <a href="https://github.com/Dev-Art-Solutions/InferHub/releases/tag/v3.126.0">GitHub</a>, and the documentation is at <a href="https://inferhub.devart.solutions/#idocs_mcp_services">inferhub.devart.solutions</a>.</p>
