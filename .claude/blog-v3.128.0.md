slug: inferhub-3-128-an-embedding-takes-the-door-a-chat-takes
title: InferHub 3.128: the limits you set for a client now hold for embeddings too
id: NOT POSTED — the blog connector needed authorization in this session (2026-12-08)

<p>InferHub lets you give each client of your fleet its own key and its own limits: which models it may use, how many requests a minute, how many tokens a day. Those limits have been checked for chat since version 2.7. They were never checked for embeddings, the requests that turn text into vectors for search.</p>

<p>That left three gaps:</p>
<ul>
<li>A client allowed to use one chat model could embed with any model on the fleet.</li>
<li>A client that had spent its daily token budget could go on embedding. Every embedded token was counted, and nothing ever read the count.</li>
<li>The limits on requests per minute and on requests at once did not apply.</li>
</ul>

<h2>What changed</h2>
<ul>
<li><strong>A client's limits now hold for embeddings.</strong> The answers are the ones a chat gets: not found for a model outside the client's list, "too many requests" over a rate, "payment required" over the daily budget. This covers the three embedding addresses (<code>/api/embed</code>, <code>/api/embeddings</code>, <code>/v1/embeddings</code>) and embeddings sent as a batch file.</li>
<li><strong>A client cannot find out which models exist but are not for it.</strong> The answer for a model outside its list is word for word the answer for a model nobody has.</li>
<li><strong>An embedding waits its turn.</strong> When every machine that holds the model is as busy as its owner allows, the request waits for a free place, up to a limit you set, and is then told to try again later. Before, it was sent anyway.</li>
<li><strong>An embedding is sent again when its machine drops out.</strong> If another machine holds the model, the request goes there. Before, the caller got an error.</li>
<li><strong>A model that is there but cannot answer is reported as such.</strong> If the only machine holding it has a stopped model server, or its owner paused it, the answer says so and says when to try again. Before, the answer was "no such model", which sends people to download a model they already have.</li>
<li><strong>Background work stays in the background.</strong> If you use priority classes, embeddings from a background client, a batch for example, leave the last free places to other work.</li>
</ul>

<h2>If you upgrade</h2>
<p>If a client has a list of allowed models and calls an embedding address itself, add its embedding model to the list. Otherwise that call is refused from this version on. Clients without limits are not affected.</p>

<p>For a client limited to <code>llama3</code> that asks for an embedding model, the answer is now:</p>
<pre><code>404
{"error":"no node is advertising embedding model 'all-minilm:22m'"}</code></pre>

<h2>Checked</h2>
<ul>
<li>A coordinator and one machine with a real model server, four clients with different limits. The same 14 checks were run on the build from source and on the published 3.128.0 images, and all 14 passed on both. The published 3.127.1 passed 6 of them.</li>
<li>A client limited to its chat model was refused on all three embedding addresses, with the answer of a model nobody has. It could still chat.</li>
<li>With two requests a minute allowed, the third embedding was refused. With a budget of five tokens a day, the second was refused.</li>
<li>Behind a chat of 2.1 seconds on a machine with one place, the embedding waited 1.5 seconds and was answered. Behind a chat of 8.2 seconds with a wait limit of 4 seconds, it was told to try again after 4.1 seconds.</li>
<li>A batch of two embeddings from the limited client was refused line by line, and nothing was sent to the machine.</li>
</ul>

<h2>What we have not shown</h2>
<ul>
<li>Sending an embedding to a second machine, the answer for a stopped model server, and background embeddings held back by priority classes were checked by automated tests only, not on running machines.</li>
<li>The embeddings InferHub makes on its own when you upload documents or search a collection are not checked against the client's list of models. Those requests are limited by which collections the client may use.</li>
<li>A node running on its own, without a coordinator, has no clients with limits, so nothing changes there.</li>
</ul>

<p>The release notes are on <a href="https://github.com/Dev-Art-Solutions/InferHub/releases/tag/v3.128.0">GitHub</a>, and the documentation is at <a href="https://inferhub.devart.solutions/#idocs_embed_admission">inferhub.devart.solutions</a>.</p>
