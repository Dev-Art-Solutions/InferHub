id: 6b2cf01d06760687ee0bae3e
url: https://blog.devart.solutions/blog/inferhub-3-144-retrieval-limits
slug: inferhub-3-144-retrieval-limits
title: InferHub 3.144: a spent budget now stops a search, not only a chat
excerpt: Ingesting documents, writing vectors from text and searching a collection now count against a client's rate, concurrency and daily token budget, the same as a chat. Until now those embeddings were counted and refused nothing.

<p>An InferHub coordinator can give each client its own limits: how many requests at once, how many per minute, how many tokens per minute and per day. Chat has respected them since 2.7, and direct embedding calls since 3.128. One part of the API was left out. The routes that fill and search document collections make the fleet compute embeddings too, and those embeddings were counted against the client but never refused. A key whose daily budget was spent could keep ingesting a library. A key allowed one request per minute could search as often as it liked. InferHub 3.144 closes that gap.</p>

<h2>Which routes</h2>
<ul>
<li>Adding a document to a collection, whether the coordinator or a node owns it.</li>
<li>Writing or querying vectors from text on <code>/api/vector</code>. A vector you computed yourself is just a store operation, so it is not checked.</li>
<li>Searching a collection, and searching several at once.</li>
</ul>
<p>Each request is checked once, before anything is embedded. The answers are the ones a chat gets: <code>429</code> with a <code>Retry-After</code> when a rate or concurrency limit is reached, and <code>402</code> until UTC midnight when the daily budget is spent.</p>
<pre><code>HTTP/1.1 429 Too Many Requests
Retry-After: 59

{"error":"client 'team-a' exceeded 1 requests per minute","retryAfterSeconds":59}</code></pre>

<h2>What stays the same</h2>
<p>Clients with no limits see no change. Reading a collection is not checked. The list of models a key may use is not asked a second time here: since 3.135 the model is checked where it is embedded, and the operator's default embedding models still work for every key, so a key limited to its chat models can still search the collections it was given. The search that a chat runs for itself is part of that chat and counted once, with it.</p>
<p>One practical note: a key that drives a large ingest now spends its rate on it. If the same key also serves people chatting, give the ingest its own key.</p>

<h2>The next route will not be the hole</h2>
<p>The check sits on each route rather than deep inside, because the deep place is also used by a chat's own search, and checking there would count that chat twice. A per-route check has a known weakness: someone adds a new route and forgets it. So a test reads the coordinator's own route table and fails if any route that writes to or searches a collection does not take the check.</p>

<h2>Checked on the published release</h2>
<p>We ran the published 3.144.0 coordinator against a real node and a small embedding model on a CPU. Each of the six routes answered once and refused the second request within the minute. A key with a budget of one token was refused after its first search. A vector sent ready-made and a document listing were not refused. The same script against 3.143.0 shows the gap: every one of those limits let the request through.</p>

<h2>Not established</h2>
<ul>
<li>A node running on its own has no client limits, so nothing changed there.</li>
<li>Two requests racing for a single concurrency slot were not raced over the network. The counter is the one chat has used for years.</li>
<li>A search with an allowed embedding model of the wrong size still answers with a server error instead of a clear refusal. That was found in 3.135 and is still open.</li>
</ul>
<p>The release is on <a href="https://github.com/Dev-Art-Solutions/InferHub/releases/tag/v3.144.0">GitHub</a>, and the details are on <a href="https://inferhub.devart.solutions/#idocs_retrieval_limits">the InferHub site</a>.</p>
