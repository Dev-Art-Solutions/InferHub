id: 6b0b5c9df12b8980f6e3a4e3
slug: inferhub-3-118-a-job-kept-across-a-restart
title: InferHub 3.118: a job kept across a restart, and asked in OpenAI's shape

<p>Since 3.103 a long chat can be a <strong>job</strong>. The coordinator answers at once with an id, runs the request, and keeps a status that the caller, the node and the coordinator all follow. Until now that status lived only in the coordinator's memory. Updating the coordinator, or a crash, turned every job id a caller held into a 404, as if the job had never existed. An answer nobody had fetched yet was lost.</p>

<h2>What changed</h2>
<ul>
<li><strong>Jobs can be kept on disk.</strong> With <code>Jobs:Persistence=file</code> the coordinator keeps each job's record, and a finished job's answer, in a directory of its own. When it starts again it reads them back before it answers anything. A caller that asks for its answer after a restart gets it.</li>
<li><strong>Answers are kept for the retention window and not one second longer.</strong> The window is counted again when the coordinator starts, so one that was down for a day deletes yesterday's answers before serving its first request. Deleting a job removes its files at once.</li>
<li><strong>The request is never written to disk.</strong> A job that was waiting or generating when the coordinator stopped comes back as failed, with the code <code>hub_restarted</code> and a sentence telling the caller to submit it again. It is not sent a second time, because the coordinator kept no copy of what was asked.</li>
<li><strong>Jobs speak OpenAI's shape too.</strong> Under <code>/v1/jobs</code> a job takes the same body as <code>/v1/chat/completions</code>, and its result is the same <code>chat.completion</code> object, with the job's id in it. A program already written against an OpenAI SDK can submit a long answer as a job without learning a second request format.</li>
</ul>
<p>Nothing is written unless you turn it on: by default jobs stay in memory, exactly as before.</p>

<h2>Checked</h2>
<p>A coordinator and a node built from source, the node on a small local model (<code>smollm:135m</code>), with jobs kept on disk:</p>
<ul>
<li>A job submitted under <code>/v1/jobs</code> finished. The coordinator was stopped and started, and the same <code>chat.completion</code> came back from the job's result, word for word.</li>
<li>A long story was cut by a stop while it was being written. After the start it reported <code>hub_restarted</code> and was not sent again. The prompt was in none of the files on disk.</li>
</ul>

<h2>What we have not shown</h2>
<ul>
<li>A cluster of coordinators. Each keeps its own directory, so a standby that takes over does not know the old coordinator's jobs.</li>
<li>Jobs on a node running without a coordinator. It still has none.</li>
</ul>
