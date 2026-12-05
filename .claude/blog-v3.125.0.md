slug: inferhub-3-125-tool-workers-on-windows
title: InferHub 3.125: speech tools run natively on Windows answer their first request
id: 6b140fb5b2ae9ba05985e899 (created 2026-12-05)

<p>An InferHub node can run tools beside its language models: speech-to-text with Whisper, text-to-speech with Piper, a reranker, picture models. Each tool is a small Python program the node starts and talks to through its standard input and output. In the published container images these run on Linux. You can also run them on a Windows machine, from your own Python environment, by giving the node a short description of each tool.</p>

<p>On Windows, the first request to Piper or Whisper waited five minutes and then failed. The last release noted this and left it for this one.</p>

<h2>What was wrong</h2>
<p>A tool reads its requests from its standard input, and each request runs on a separate thread so a cancel can still reach it. On Windows, while one thread waits to read from that input, a certain question about the same input also has to wait. The numerical library both tools load on their first request asks that question while it loads. So the request stopped in the middle of loading the library and stayed there until the next message came in on the input. That message was the node's cancel, five minutes later.</p>
<p>InferHub had hit this twice before, with the reranker and the Bulgarian voice. Both times that one tool was changed to load its libraries at startup. Piper and Whisper were left as they were because they had never failed, and they had never been run natively on Windows.</p>

<h2>What changed</h2>
<ul>
<li><strong>The fix is in the shared library every tool uses.</strong> On Windows, a tool now reads its requests from its own copy of the input and points the standard input at nothing. A library that asks about the standard input gets an answer at once. Every tool built on InferHub's worker library gets the fix, including tools you wrote yourself. Linux is unchanged.</li>
<li><strong>Whisper checks the graphics card when it loads a model.</strong> On a Windows machine with an NVIDIA card but without NVIDIA's CUDA libraries, Whisper failed its first request and froze on its second. On Linux it already noticed this at load and switched to the processor. Now it runs one second of silence right after loading. If the card cannot do the work, it switches to the processor there, and the log says what to install to use the card.</li>
</ul>

<h2>Checked</h2>
<ul>
<li>A coordinator and a node on a Windows machine, with Piper and Whisper in a local Python environment. The first Bulgarian sentence was spoken in about a second instead of five minutes. Whisper turned it back into text on the processor, because that machine has the card but not the CUDA libraries.</li>
<li>The same check with the code from the published images: the previous release's version waited the full five minutes and failed, and this release's version answered in about a second.</li>
<li>A new automated test asks the standard input that question from inside a request. On Windows, without the fix, it fails after fifteen seconds.</li>
</ul>

<h2>What we have not shown</h2>
<ul>
<li>The new test only means something on Windows. Our automated builds run on Linux, where it passes either way.</li>
<li>Whisper on a Windows machine that has the CUDA libraries was not run. The new check costs it one short pass at load.</li>
<li>The tool descriptions shipped with InferHub are still written for Linux. On Windows you still write your own and set up your own Python environment. This release makes that work. It does not ship it ready-made.</li>
</ul>

<p>The release notes are on <a href="https://github.com/Dev-Art-Solutions/InferHub/releases/tag/v3.125.0">GitHub</a>, and the documentation is at <a href="https://inferhub.devart.solutions/#idocs_windows_tool_workers">inferhub.devart.solutions</a>.</p>
