slug: inferhub-3-131-the-fleet-answers-googles-gemini-api
title: InferHub 3.131: the Gemini CLI and Google's SDKs run against your own machines
id: 6b1aa61a1d4a3a4e8ba3aee6 (posted 2026-12-10, EN visible)

<p>InferHub turns the machines you own into one address that programs send their AI requests to. A program could already talk to that address the way Ollama's programs do, the way OpenAI's programs do, and the way Anthropic's do. Google's Gemini API had no way in. The Gemini CLI uses it, and so do Google's <code>google-genai</code> SDKs and the tools built on them.</p>

<p>From version 3.131 InferHub answers it, with models that run on your own machines.</p>

<h2>What you change</h2>
<p>In a program that uses Google's SDK, two things: the address and the model name.</p>
<pre><code>from google import genai
from google.genai import types

client = genai.Client(api_key="YOUR_KEY",
                      http_options=types.HttpOptions(base_url="http://your-coordinator:5080"))

response = client.models.generate_content(model="qwen3.8", contents="Why is the sky blue?")
print(response.text)</code></pre>
<p>For the Gemini CLI, set its base-URL variable to your coordinator, its API-key variable to your InferHub key, choose API-key sign-in in its settings, and pick a model your machines hold. The README has the exact lines.</p>
<p>The key is an ordinary InferHub client key, and the limits you gave that client still apply. Nothing changes on the machines that run the models. Both versions of Google's paths are answered: the Gemini CLI uses one, the current Python SDK the other.</p>

<h2>What works</h2>
<ul>
<li><strong>Text</strong>, as one answer or streamed, with a system instruction and a whole conversation.</li>
<li><strong>Functions.</strong> The model asks for a function, your program runs it and sends the result back, and the model uses it. The SDK's automatic function calling, where you hand it a Python function, works too.</li>
<li><strong>Pictures</strong> sent with the request, for models that can see.</li>
<li><strong>Thinking.</strong> When you ask for it, a model's reasoning comes back as parts marked as thoughts, beside the answer.</li>
<li><strong>Answers in a fixed JSON shape</strong>, from Google's schema format or plain JSON Schema.</li>
<li><strong>Embeddings</strong>, one text or a batch, with the same limits as every other embedding request.</li>
<li><strong>A cut answer says so.</strong> When an answer reaches its length limit, it ends with the reason Google uses for that.</li>
</ul>

<h2>What does not</h2>
<ul>
<li><strong>Nothing is kept.</strong> Google can cache content and hold uploaded files for later requests. InferHub keeps no one's prompts or files, so a request that points at either is refused with a sentence saying to send the content inline.</li>
<li><strong>Google's own tools</strong>, such as Google Search and code execution, run on Google's servers. If a request offers one, the model is not told about it, and a response header names what was left out.</li>
<li><strong>A key in the address</strong> is not read. Google's examples sometimes put it there, where every proxy on the way writes it to a log. The key goes in a header, and the refusal says which.</li>
<li><strong>Counting tokens before sending</strong> is refused. There is no tokenizer here for the models you run; the real counts come with every answer.</li>
<li>More than one answer per request, audio or picture output on this route, and shortened embedding vectors are refused by name.</li>
</ul>

<h2>Checked</h2>
<ul>
<li>The official <code>google-genai</code> Python SDK against a coordinator with one machine, and against a single machine with no coordinator, both with a real Ollama: answers, both kinds of stream, a function called and its result used, automatic function calling, a JSON answer, embeddings, a picture, a model's thoughts, a cut answer, and each refusal.</li>
<li>A client limited to one model was refused another, and a client over its rate limit was told when to retry, both in the error format Google's SDKs read.</li>
<li>The Gemini CLI answered a prompt through the coordinator, and in a second run read a file with its own tool and quoted it back.</li>
</ul>

<h2>What we have not shown</h2>
<ul>
<li>The Gemini CLI running a tool that needs approval, such as a shell command. Only a read-only tool was run.</li>
<li>Google Cloud's Vertex AI addresses are not answered, and Vertex clients were not tried.</li>
<li>Only the Python SDK and the Gemini CLI were used, and only Ollama machines. Other model servers, and requests passed on to a cloud provider, were not run.</li>
</ul>

<p>The release notes are on <a href="https://github.com/Dev-Art-Solutions/InferHub/releases/tag/v3.131.0">GitHub</a>, and the documentation is at <a href="https://inferhub.devart.solutions/#idocs_gemini_api">inferhub.devart.solutions</a>.</p>
