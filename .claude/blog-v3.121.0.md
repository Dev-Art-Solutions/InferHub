id: 6b0f7d7d658609626555cf0b
slug: inferhub-3-121-text-jobs-across-a-coordinator-cluster
title: InferHub 3.121: text jobs across a cluster of coordinators

<p>InferHub can run several coordinators side by side behind a load balancer, each with its own machines, any of them answering any request (since 3.92). A long chat can also be submitted as a <strong>job</strong>: answered at once with an id, followed, and read when it is done (since 3.103). Until now the two did not work together. A job lived on the coordinator that accepted it. Ask the next coordinator the balancer picked and the job did not exist. Submit a job for a model only another coordinator's machines had, and it waited ten minutes and failed. A finished answer kept on disk went with the machine.</p>

<h2>What changed</h2>
<ul>
<li><strong>A job goes where the model is.</strong> A job for a model none of this coordinator's machines hold, and another coordinator's do, is handed to that coordinator. The caller gets the id back as usual.</li>
<li><strong>Its id works on any coordinator.</strong> Status, result, the live event stream and cancel can be asked of whichever coordinator the balancer picks. The one that does not hold the job passes the question to the one that does.</li>
<li><strong>Jobs can be kept in the cluster's own database.</strong> With <code>Jobs:Persistence=postgres</code>, each job's record and a finished answer go into the Postgres the coordinators already share. A finished answer can then be read after the coordinator that produced it is gone. A job that was still running there comes back as failed, says which coordinator stopped, and is not run a second time, because the request itself is never stored.</li>
<li><strong>"Not here" and "not now" are different answers.</strong> For the few seconds before the others notice a coordinator is gone, asking for its job gets "ask again" with a retry time, not "no such job".</li>
<li><strong>A standby coordinator now refuses new jobs</strong> on both job routes. Before, one of the two accepted a job it had no machine to run.</li>
</ul>

<h2>Checked</h2>
<p>On the published coordinator image: two coordinators over one Postgres, with two machines connected to the second one only, a small local model on one and a deliberately slow one on the other.</p>
<ul>
<li>Both jobs were submitted on the first coordinator and handed to the second. The finished answer was read through the first.</li>
<li>The second coordinator was killed while the slow job was running. Asked right away, the first answered "ask again". A few seconds later it answered that the job had stopped with the second coordinator and was not run again. The finished answer was still readable from the first one alone.</li>
<li>No stored record held a prompt.</li>
</ul>
<p>Building it found one thing worth fixing before release: in the first version, those few seconds answered "no such job", which tells a caller to give the job up.</p>

<h2>What we have not shown</h2>
<ul>
<li>Listing your jobs shows only the ones on the coordinator you ask.</li>
<li>A retry with the same <code>Idempotency-Key</code> that lands on another coordinator starts a second job.</li>
<li>Picture jobs are still kept per coordinator.</li>
<li>The standby setup (one coordinator waiting to take over) runs the same code, but only the side-by-side setup was run live.</li>
</ul>
