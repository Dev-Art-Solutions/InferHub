id: 6b104a09b2bb910c1b48024b
slug: inferhub-3-122-a-file-of-requests-in-a-file-of-answers-out
title: InferHub 3.122: a file of requests in, a file of answers out

<p>Some work is not a conversation. Ten thousand product descriptions to rewrite, a corpus to embed, a test set to score overnight. Until now that meant ten thousand separate requests to InferHub, or ten thousand jobs whose ids the caller had to keep. Each was handled correctly, but nothing on the coordinator knew they belonged together, and nothing kept them from crowding out the people using the same machines at that moment.</p>

<p>InferHub 3.122 speaks <strong>OpenAI's Batch API</strong>. Upload a file with one request per line, create a batch from it, and come back later for a file of answers. Any OpenAI SDK does this already, so nothing new has to be learned:</p>

<pre><code>f = client.files.create(file=open("requests.jsonl", "rb"), purpose="batch")
b = client.batches.create(input_file_id=f.id, endpoint="/v1/chat/completions", completion_window="24h")
b = client.batches.retrieve(b.id)
answers = client.files.content(b.output_file_id).text</code></pre>

<h2>What it does</h2>
<ul>
<li><strong>Each line is an ordinary request.</strong> It goes through the same limits, routing, queues and usage counting as if the client had sent it itself. Chat, completions and embeddings are supported.</li>
<li><strong>A few at a time, behind everyone else.</strong> Each batch has four lines in flight at once. When priority classes are on, those lines run as background work, so interactive traffic goes first.</li>
<li><strong>A busy fleet is waited out, not failed.</strong> If every machine is full, or the client has hit its own rate limit, the line waits and tries again until the batch's 24-hour window ends.</li>
<li><strong>Answers come back in the order asked.</strong> One file holds the answers, a second holds the lines that did not get one, each with its reason. A batch can be cancelled. The lines already answered are kept.</li>
<li><strong>A bad file is refused before anything runs.</strong> A duplicate id or a line for the wrong endpoint fails the whole batch, and the error says which line.</li>
<li><strong>Nothing is written to disk.</strong> The files are prompts and answers. They stay in the coordinator's memory for a day or until deleted, within a size limit the operator sets. A restart loses them. That is on purpose: InferHub has never stored a request.</li>
</ul>

<h2>Checked</h2>
<p>With the official OpenAI Python SDK, unchanged, against a coordinator and a machine running a small local model:</p>
<ul>
<li>Twelve arithmetic questions and one line for a model that does not exist: twelve correct answers in about ten seconds, three at a time, and one "model not found" in the error file.</li>
<li>Five lines of text to embed: five vectors.</li>
<li>A file whose line pointed at the wrong endpoint: a failed batch naming line 1.</li>
<li>Twenty long stories, cancelled after four seconds: the five already written were kept, the other fifteen were marked cancelled and never sent.</li>
<li>Neither process's log contained a prompt or an answer.</li>
</ul>

<h2>What we have not shown</h2>
<ul>
<li>A batch running under heavy interactive traffic, measuring how much the background priority actually yields.</li>
<li>Very large files: the checks used a few kilobytes, not tens of megabytes over many hours.</li>
<li>A cluster of coordinators with real members. Finding a batch on the coordinator that holds it is tested with stand-ins.</li>
<li>Batches on a single machine without a coordinator, and keeping batches across a restart, are not offered.</li>
</ul>
