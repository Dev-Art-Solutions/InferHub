id: 6b2e373b31a790fdc4354fcf
url: https://blog.devart.solutions/blog/inferhub-3-145-wrong-length-is-a-400
slug: inferhub-3-145-wrong-length-is-a-400
title: InferHub 3.145: a search with the wrong embedding model now says so
excerpt: A collection filled by one embedding model and searched with another of a different size used to answer with a bare server error. Now a search, a multi-collection search and a chat with retrieval answer 400 with a sentence that names the model, both sizes and the fix.

<p>Every document collection in InferHub holds vectors of one length: the length produced by the embedding model that filled it. <code>nomic-embed-text</code> gives 768 numbers per vector, <code>all-minilm</code> gives 384. To search a collection, the question has to be embedded by a model of the same length, or there is nothing to compare.</p>
<p>That is easy to get wrong without noticing. A coordinator has one setting for the model that embeds ingested documents and another for the model that embeds questions, and nothing makes them agree. Until now, when they disagreed, a search, a search across several collections, and a chat with inline retrieval all answered with a bare <code>500</code> and an empty body. The routes that write and query vectors directly already said <code>400</code>. We found the gap in 3.135; 3.145 closes it.</p>

<h2>What you get now</h2>
<p>The question is checked once, right after it is embedded and before any store or node is asked. If its length is not the collection's, the answer is a <code>400</code> that tells you what happened and what to do:</p>
<pre><code>HTTP/1.1 400 Bad Request

{"error":"embedding model 'all-minilm:22m' gives vectors of 384 dimensions; collection 'docs' holds vectors of 768. Ask with the model the collection was filled with (embeddingModel on a search, X-InferHub-Retrieve-Model on a chat)","code":"embedding_dimension_mismatch"}</code></pre>
<ul>
<li><strong>A search</strong> answers as above.</li>
<li><strong>A search across several collections</strong> still answers. The collection that cannot be searched with that model is marked <code>refused</code> with the same sentence, and the others return their matches.</li>
<li><strong>A chat with retrieval</strong> is refused in its own format: Ollama, OpenAI Chat Completions and Responses, Anthropic Messages and Gemini. OpenAI clients also get <code>code: embedding_dimension_mismatch</code>. The chat itself is not sent to the model.</li>
<li>The same happens on a node running on its own, and on a node that owns a collection for the coordinator: it refuses, and the coordinator passes the refusal on.</li>
</ul>

<h2>Why not just answer the chat without the documents</h2>
<p>A coordinator can be set to pass a chat through when retrieval cannot happen, for example when no node holds the embedding model at the moment. We kept that setting out of this case on purpose. An outage ends. A model of the wrong size never matches, so passing the chat through would answer every request without the documents it asked for, and nothing would say why. A clear refusal is the kinder failure.</p>

<h2>Checked live</h2>
<p>We set up a coordinator the way this mistake usually happens: documents embedded with <code>nomic-embed-text</code> (768) and questions with <code>all-minilm</code> (384), over a real node on a CPU. All nine checks passed: the clear <code>400</code> on a search, the refused source in a multi-collection search, the refusal in three chat formats, and the same requests succeeding once they named the right model. The same script against 3.144 shows the old behaviour: five of those requests answered <code>500</code> with nothing in the body.</p>
<p>We then ran the published 3.145.0 coordinator the same way, nine of nine, and the published node on its own, with its corpus filled by one model and searched with the other: a clear refusal, and an answer once the search named the right model.</p>

<h2>Not established</h2>
<ul>
<li>Each search now reads the collection's length from the store once. For the built-in store that is a memory lookup; for Qdrant and Postgres it is one extra request.</li>
<li>Adding documents with a model of the wrong size was already refused for the built-in store and was not checked again on Qdrant or Postgres.</li>
<li>Found while setting up the check, and not changed here: the coordinator matches model names exactly, so a request for <code>nomic-embed-text</code> does not reach a node that lists it as <code>nomic-embed-text:latest</code>.</li>
</ul>
<p>The release is on <a href="https://github.com/Dev-Art-Solutions/InferHub/releases/tag/v3.145.0">GitHub</a>, and the details are on <a href="https://inferhub.devart.solutions/#idocs_retrieval_dimension">the InferHub site</a>.</p>
