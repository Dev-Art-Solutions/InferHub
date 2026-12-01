id: 6b0e13c366388ebdbcd9372b
slug: inferhub-3-120-text-jobs-on-a-node-with-no-coordinator
title: InferHub 3.120: text jobs on a node with no coordinator

<p>An InferHub node can run on its own, without a coordinator: one machine, its own engine, its own API. Since 3.103 a long chat can be submitted as a <strong>job</strong>, answered at once with an id, followed and read when it is done. Until now only a coordinator did that. A node on its own answered the job routes with a 404, so the owner of a single machine had no way to hand it a long answer and come back for it later.</p>

<h2>What changed</h2>
<ul>
<li><strong>A node on its own now serves jobs.</strong> <code>/api/jobs</code> and <code>/v1/jobs</code> take the same requests as on a coordinator, show the same status and give the same answer. Under <code>/v1/jobs</code> that answer is the <code>chat.completion</code> object an OpenAI SDK already reads.</li>
<li><strong>Everything from the last two releases comes with it.</strong> An <code>Idempotency-Key</code> makes a retried submit the same job. With <code>Jobs:Persistence=file</code>, a finished answer is still there after the node restarts, and the request itself is never written to disk.</li>
<li><strong>It is the same code.</strong> The job, how long it is kept and what a caller sees moved into the library both programs share. Only the part that runs a job is different: a coordinator picks a machine, a node runs the job on its own engine. So the two cannot drift apart.</li>
<li><strong>A busy node makes a job wait instead of refusing it.</strong> With a limit of one request at a time, a second job waits as queued and starts when the first one is done.</li>
</ul>

<h2>Checked</h2>
<p>On the published node image, on its own, with its data on a Docker volume, a small local model (<code>smollm:135m</code>), one request at a time and jobs kept on disk:</p>
<ul>
<li>The same submit sent twice with one key gave one job, and it finished.</li>
<li>A second long job waited as queued while the first one ran.</li>
<li>After the container was stopped and started, the finished answer came back word for word. The two jobs cut off by the stop said so, one while it was running and one while it was waiting, and neither was run a second time. The prompts were in none of the files on disk.</li>
</ul>

<h2>What we have not shown</h2>
<ul>
<li>A cluster of coordinators still keeps jobs separately on each one.</li>
<li>The Windows setup does not ask about jobs. A node installed as a service reads the setting like any other.</li>
</ul>
