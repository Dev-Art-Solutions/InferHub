slug: inferhub-3-127-a-long-tool-call-says-how-far-it-is
title: InferHub 3.127: a picture asked by an assistant reports its progress, and stopping the assistant stops the card
id: 6b16067431acc09acfbeae36 (created 2026-12-07)

<p>The last release let assistants such as Claude call InferHub for pictures, speech, video and document search through MCP, the protocol assistants use to reach outside tools. A picture can take a minute or more on a busy graphics card, and that showed two problems.</p>

<p>The first was silence. The assistant sent its request and heard nothing until the picture was finished. The person saw no sign of work, and an assistant with a time limit on its tools could give up on a slow card.</p>

<p>The second was that stopping did nothing. When a person stops an assistant in the middle of a tool call, the assistant sends a short message saying it has cancelled. InferHub read that message and ignored it, so the card went on drawing a picture nobody was waiting for.</p>

<h2>What changed</h2>
<ul>
<li><strong>A call can ask for progress, and then it gets it.</strong> MCP lets an assistant attach a progress token to a tool call. When it does, InferHub now answers with a stream: progress messages while the tool runs, and the result at the end. A call without a token is answered the way it was before, in one piece.</li>
<li><strong>A picture reports its real steps.</strong> The program that draws the picture already counts its steps, so the assistant now hears "step 12 of 30" as it happens.</li>
<li><strong>Other tools say they are still working.</strong> Chat, speech and the rest have no steps to count. Every ten seconds they report how long the call has been running. The interval is a setting, and zero turns it off.</li>
<li><strong>A cancel stops the work.</strong> When the assistant says it has cancelled a call, InferHub stops the request under it, all the way to the machine with the graphics card. A picture that was being drawn ends as cancelled. Only the caller who started a call can cancel it.</li>
<li><strong>The bridge for Claude Desktop does both.</strong> The <code>mcp-stdio</code> command from the last release now passes each progress message on the moment it arrives, and a cancel ends the request it names.</li>
</ul>

<p>What an assistant receives for a picture:</p>
<pre><code>data: {"jsonrpc":"2.0","method":"notifications/progress","params":{"progressToken":"p1","progress":0,"message":"queued, position 1"}}
data: {"jsonrpc":"2.0","method":"notifications/progress","params":{"progressToken":"p1","progress":12,"total":30,"message":"step 12 of 30"}}
data: {"jsonrpc":"2.0","id":7,"result":{ ... }}</code></pre>

<p>All of this works the same on a coordinator and on a node running on its own.</p>

<h2>Checked</h2>
<ul>
<li>A coordinator with a node, and a second node on its own, on one Windows machine. On both, a picture reported its steps from 1 to 30 as separate messages and then arrived.</li>
<li>On both, a cancel sent at step 6 ended the call, and the picture's job was recorded as cancelled.</li>
<li>A long chat reported that it was still working every two seconds, with the interval set to two.</li>
<li>Claude Code asks for progress without being told to. It was answered with a stream, both directly and through the <code>mcp-stdio</code> bridge, and reported the picture.</li>
<li>Running it for real found one bug, fixed in this release: a chat that asked for progress failed at the very end.</li>
</ul>

<h2>What we have not shown</h2>
<ul>
<li>The pictures in this check came from InferHub's test program, which counts steps like a real picture model but draws nothing useful. A real picture model on a graphics card was not run.</li>
<li>We did not see what claude.ai and ChatGPT do with progress. Both need the server at a public https address, and this check had none.</li>
<li>Whether an assistant extends its time limit when it hears progress is up to the assistant. We did not test that.</li>
<li>Video still works by asking again until the clip is ready. It reports no progress of its own.</li>
</ul>

<p>The release notes are on <a href="https://github.com/Dev-Art-Solutions/InferHub/releases/tag/v3.127.0">GitHub</a>, and the documentation is at <a href="https://inferhub.devart.solutions/#idocs_mcp_progress">inferhub.devart.solutions</a>.</p>
