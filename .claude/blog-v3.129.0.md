slug: inferhub-3-129-the-fleet-answers-anthropics-messages-api
title: InferHub 3.129: Claude Code and the Anthropic SDKs run against your own machines
id: 6b18b6163171d53c759aa920 (posted 2026-12-09, EN visible)

<p>InferHub turns the machines you own into one address that programs send their AI requests to. Until now a program could talk to that address in two ways: the way Ollama's programs do, and the way OpenAI's do. Programs written for Anthropic's API, the Anthropic SDKs and Claude Code among them, had no way in.</p>

<p>From version 3.129 they do. InferHub answers Anthropic's Messages API at <code>/v1/messages</code>, with models that run on your own machines.</p>

<h2>What you change</h2>
<p>In a program that uses the Anthropic SDK, two things: the address and the model name.</p>
<pre><code>import anthropic

client = anthropic.Anthropic(base_url="http://your-coordinator:5080", api_key="YOUR_KEY")

message = client.messages.create(
    model="qwen3.8",
    max_tokens=1024,
    messages=[{"role": "user", "content": "Why is the sky blue?"}],
)
print(message.content[0].text)</code></pre>
<p>For Claude Code, set the variable <code>ANTHROPIC_BASE_URL</code> to your coordinator's address and <code>ANTHROPIC_AUTH_TOKEN</code> to one of your InferHub keys, then start it with the name of a model your machines hold.</p>
<p>The key is an ordinary InferHub client key. The limits you gave that client still apply: which models it may use, how many requests a minute, how many tokens a day. Nothing changes on the machines that run the models.</p>

<h2>What works</h2>
<ul>
<li><strong>Text</strong>, as one answer or streamed word by word, with a system prompt.</li>
<li><strong>Tools.</strong> The model asks for a tool, your program runs it and sends the result back, and the model uses it. This is what lets Claude Code read files and run commands.</li>
<li><strong>Pictures</strong> sent with the request, for models that can see.</li>
<li><strong>Thinking.</strong> If the program asks for it, the model's reasoning comes back beside the answer.</li>
<li><strong>Answers in a fixed JSON shape.</strong></li>
<li><strong>Errors the SDK understands.</strong> A wrong key, an unknown model, a rate limit and a busy fleet each arrive in Anthropic's own form, so the SDK raises the right error and waits before it tries again.</li>
</ul>

<h2>What does not</h2>
<ul>
<li><strong>Anthropic's own tools</strong>, web search and code execution, run on Anthropic's servers. A request that names one is refused.</li>
<li><strong>Counting tokens before sending.</strong> InferHub has no way to count tokens for the models you run, and a wrong count is worse than none. The request is refused, and every answer reports the real counts.</li>
<li><strong>Pictures by web address.</strong> Send the picture itself.</li>
<li><strong>Forcing a particular tool.</strong> The request is passed on, but Ollama does not enforce it.</li>
<li><strong>Prompt caching.</strong> The markers are accepted and ignored.</li>
</ul>

<h2>One more change, for everyone</h2>
<p>When a model on an Ollama machine stopped because it reached the length limit of the answer, InferHub reported that the answer had finished normally. Now it reports that the answer was cut. This holds for programs that use the OpenAI and Ollama forms too. If your program continues an answer that was cut, it will start doing so.</p>

<h2>Checked</h2>
<ul>
<li>The official Anthropic Python SDK against a coordinator with one machine, and against a single machine with no coordinator, both with a real Ollama. 37 of 37 checks passed on the build from source and again on the published 3.129.0 images: answers, streams, a tool used and its result returned, a picture described, thinking shown when asked, and each refusal raised as the SDK's own error.</li>
<li>Claude Code answered a prompt through the coordinator. In a second run it read a file with its own tool and answered from it.</li>
</ul>

<h2>What we have not shown</h2>
<ul>
<li>Claude Code sends about 30 000 tokens of its own instructions before your first word, so it needs a model with room for that. On a model with a 32 000-token context, one of our runs failed on its second step for lack of room, and the same run repeated passed. We did not find what differed.</li>
<li>Only the Python SDK was used. The TypeScript SDK was not run.</li>
<li>Only Ollama machines were used. Other model servers, and requests passed on to a cloud provider, were not run.</li>
</ul>

<p>The release notes are on <a href="https://github.com/Dev-Art-Solutions/InferHub/releases/tag/v3.129.0">GitHub</a>, and the documentation is at <a href="https://inferhub.devart.solutions/#idocs_messages">inferhub.devart.solutions</a>.</p>
