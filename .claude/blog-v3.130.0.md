slug: inferhub-3-130-the-fleet-answers-openais-responses-api
title: InferHub 3.130: Codex and OpenAI's Responses API run against your own machines
id: 6b19e3d1046c4118ac3d3e7a (posted 2026-12-10, EN visible)

<p>InferHub turns the machines you own into one address that programs send their AI requests to. A program could already talk to that address the way Ollama's programs do, the way OpenAI's Chat Completions programs do, and since 3.129 the way Anthropic's do. OpenAI's newer API, the Responses API, had no way in. Codex CLI uses it, and so do the OpenAI SDKs' <code>responses.create</code> and many agent frameworks.</p>

<p>From version 3.130 InferHub answers it at <code>/v1/responses</code>, with models that run on your own machines.</p>

<h2>What you change</h2>
<p>In a program that uses the OpenAI SDK, two things: the address and the model name.</p>
<pre><code>from openai import OpenAI

client = OpenAI(base_url="http://your-coordinator:5080/v1", api_key="YOUR_KEY")

response = client.responses.create(
    model="qwen3.8",
    instructions="Answer in one sentence.",
    input="Why is the sky blue?",
)
print(response.output_text)</code></pre>
<p>For Codex CLI, add a provider to its <code>config.toml</code> with your coordinator's <code>/v1</code> address, the name of the variable that holds your InferHub key, and <code>wire_api = "responses"</code>, then pick a model your machines hold.</p>
<p>The key is an ordinary InferHub client key, and the limits you gave that client still apply. Nothing changes on the machines that run the models.</p>

<h2>What works</h2>
<ul>
<li><strong>Text</strong>, as one answer or streamed, with instructions and a whole conversation sent as a list of items.</li>
<li><strong>Tools.</strong> The model asks for a function, your program runs it and sends the result back, and the model uses it. Groups of functions under one name, which Codex sends on every request, work too.</li>
<li><strong>Pictures</strong> sent with the request, for models that can see.</li>
<li><strong>Thinking.</strong> A model's reasoning comes back as its own item beside the answer.</li>
<li><strong>Answers in a fixed JSON shape.</strong></li>
<li><strong>A cut answer says so.</strong> When an answer reaches its length limit, the response is marked incomplete rather than finished.</li>
</ul>

<h2>What does not</h2>
<ul>
<li><strong>Nothing is kept.</strong> OpenAI can store a response so that the next request refers to it by id. InferHub keeps no one's prompts or answers, so every response says it was not stored, and a request that refers to an earlier one is refused with a sentence saying to send the conversation again. Codex already sends it every time.</li>
<li><strong>OpenAI's own tools</strong>, such as web search and code interpreter, run on OpenAI's servers. If a request offers one, the model is not told about it, and a response header names what was left out. If a request requires one, it is refused.</li>
<li><strong>Counting tokens before sending</strong> is refused. There is no tokenizer here for the models you run; the real counts come with every answer.</li>
</ul>

<h2>Checked</h2>
<ul>
<li>The official OpenAI Python SDK against a coordinator with one machine, and against a single machine with no coordinator, both with a real Ollama: answers, streams in order, a function called and its result used, a JSON answer, a model's reasoning, a cut answer, and each refusal.</li>
<li>Codex CLI answered a prompt through the coordinator, and in a second run asked for commands over several turns.</li>
</ul>

<h2>What we have not shown</h2>
<ul>
<li>Codex running a command. On our Windows machine its own sandbox blocked every command before it ran, so what went through InferHub was the request, Codex's report that it was blocked, and the model's next answer.</li>
<li>A request can say that the model must call a tool. Ollama does not enforce that, and a small model sometimes answered in text instead.</li>
<li>Only Ollama machines were used. Other model servers, and requests passed on to a cloud provider, were not run.</li>
</ul>

<p>The release notes are on <a href="https://github.com/Dev-Art-Solutions/InferHub/releases/tag/v3.130.0">GitHub</a>, and the documentation is at <a href="https://inferhub.devart.solutions/#idocs_responses">inferhub.devart.solutions</a>.</p>
