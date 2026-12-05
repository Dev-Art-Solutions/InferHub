slug: inferhub-3-124-tool-weights-for-a-sealed-node
title: InferHub 3.124: a sealed node's speech and picture models download through its coordinator
id: 6b137de8508e932ed6a5fe75 (created 2026-12-05)

<p>A sealed InferHub node is one that reaches nothing outside its own network except its coordinator. Since 3.82, everything such a node downloads goes through the coordinator: language models, Hugging Face files, its own updates. One kind of download was left out. The tools that turn speech into text, text into speech, rerank search results or draw pictures could not fetch their models at all. A sealed node with them refused to start until downloading was switched off, and then someone had to copy the model files onto the machine by hand.</p>

<p>In InferHub 3.124 those tools download through the coordinator too, like everything else on a sealed node.</p>

<h2>How it works</h2>
<ul>
<li><strong>The tools ask the node, and the node asks the coordinator.</strong> The node gives its tools a local address that looks to them like Hugging Face. They use it the way they would use any mirror, so none of them had to change. The node forwards each request to its coordinator, which fetches the file and streams it back.</li>
<li><strong>The tools never hold the node's credentials.</strong> The node signs each request to its coordinator itself. The tools are third-party Python code, and they never see the secret that admits the node. A random key in the local address keeps other programs on the same machine from using it.</li>
<li><strong>What the coordinator already does still applies.</strong> If it keeps a cache, the second machine gets its speech model from the coordinator's disk instead of the internet. If the administrator has said that machines may only get models the administrator supplied, a tool asking for anything else gets an error that says exactly that, and what the administrator runs to supply it. Once supplied, it works.</li>
<li><strong>Without a coordinator, the old rule stands.</strong> A sealed node with nowhere to download from still refuses to start with downloads on, and says why.</li>
</ul>
<p>The coordinator also got better at forwarding Hugging Face downloads. It now passes on what Hugging Face says about a file before sending it to the content network, and the standard Hugging Face library needs that. Every sealed node benefits, with nothing to change on it.</p>
<p>Also in this release: speech-to-text works again in the tools container image. A newer version of an audio library had broken it, and the image build now checks it.</p>

<h2>Checked</h2>
<ul>
<li>A sealed node in the published tools container, connected to a coordinator, fetched a Bulgarian voice and a speech-to-text model through the coordinator. It then spoke a Bulgarian sentence and turned the recording back into text.</li>
<li>With the coordinator set to serve only what the administrator supplied, both tools were refused, and each error told the administrator what to do. After both models were supplied, a fresh container fetched both from the coordinator and worked.</li>
<li>Two versions of the Hugging Face library, an older and the newest, behaved the same.</li>
<li>The reranker fetched its model the same way and ranked a passage about Sofia far above one about Paris for a question about Bulgaria's capital. Its model has been renamed on Hugging Face, and the coordinator follows the rename.</li>
<li>The node was stopped gracefully and killed outright. Each time it came back, it fetched a model it had not downloaded before.</li>
</ul>

<h2>What we have not shown</h2>
<ul>
<li>The picture models were not run this way. They download with the same library as the speech-to-text model and the reranker, which were.</li>
<li>The tools running directly on Windows rather than in a container.</li>
</ul>
