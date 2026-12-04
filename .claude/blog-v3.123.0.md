id: 6b120e6ead76f355c8c2d247
slug: inferhub-3-123-a-batch-outlives-its-hub
title: InferHub 3.123: a batch outlives its hub

<p>A batch runs for hours, while InferHub's coordinator gets updated, restarted, or the machine under it reboots. Until now a restart in the middle of a batch lost all of it. The answers already written were gone, and asking for the batch afterwards returned "not found", with nothing to say how much had been done or what to send again.</p>

<p>InferHub 3.123 can keep batches across a restart. One setting, <code>Batches:Persistence=file</code>, and the coordinator writes down each batch, <strong>each answer as it arrives</strong>, and the files of answers once a batch ends.</p>

<h2>What it keeps, and what it never does</h2>
<ul>
<li><strong>The answers are kept, the requests never are.</strong> The file you upload is your prompts, and InferHub has never written a prompt to disk. That does not change. So a batch caught by a restart is not continued. It is ended, honestly, with what it had.</li>
<li><strong>A batch caught by a restart comes back as failed, with a reason.</strong> The error says "the hub restarted" and how many requests were answered. The answers are in the output file, exactly as if the batch had finished. The requests that never got an answer are listed in the error file, so you send those again and nothing else.</li>
<li><strong>Nothing is sent twice.</strong> The coordinator does not quietly rerun anything after the restart. A request is never answered twice and never charged twice.</li>
<li><strong>A finished batch is simply still there.</strong> Its answers can be downloaded after the restart as before, until the day it is kept for has passed.</li>
<li><strong>It works across a cluster too.</strong> Where several coordinators share a database, a batch is kept there instead. Any of them can hand out a finished batch, and if the one running a batch stops, another one ends it the same way a restart would.</li>
<li><strong>Batches are now visible.</strong> The admin console has a Batches panel: who started each one, its status, how many lines were answered and how many failed. The same numbers are available to a monitoring system. Neither ever shows a request or an answer.</li>
</ul>
<p>Without the setting, nothing changes: batches stay in memory, as in 3.122.</p>

<h2>Checked</h2>
<p>With the official OpenAI Python SDK, unchanged, against a coordinator and a machine running a small local model:</p>
<ul>
<li>A batch of 150 long stories was started, and the coordinator was stopped hard once six stories had come back. After the restart the batch was reported as failed because of the restart: the 27 stories that had come back by then were in the output file, and the other 123 were in the error file, marked to send again. A few seconds later the counts were the same, so nothing had been sent again.</li>
<li>A small batch that had finished before the restart came back with the same answers, byte for byte. The file of requests it was made from was gone, as intended.</li>
<li>The same with the published container image in Docker, restarted the ordinary way in the middle of the batch: the 8 stories that had come back were kept, and the other 142 were marked to send again.</li>
<li>The coordinator's data folder held the batches and their answers, and no request.</li>
</ul>

<h2>What we have not shown</h2>
<ul>
<li>Two coordinators running against one database with one stopped mid-batch. That path is tested against a real database, but not with two live coordinators.</li>
<li>A full disk while answers are being written.</li>
<li>Very large batches, with thousands of answers to read back after a restart.</li>
</ul>
