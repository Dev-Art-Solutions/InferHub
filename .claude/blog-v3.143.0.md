id: 6b2b1d7587ea5237b2c79c0c
url: https://blog.devart.solutions/blog/inferhub-3-143-signed-statements
slug: inferhub-3-143-signed-statements
title: InferHub 3.143: one signed line per day that anyone can hold the coordinator to
excerpt: The points book now publishes a signed statement at the end of every period, and every account can prove its own line against it. Then the whole community track ran again on the published images.

<p>Since 3.136 people can lend their machines to an InferHub coordinator and earn points for the work. The points live in a book where every entry carries the hash of the one before it, and since 3.137 each machine keeps a signed receipt for its own balance. One thing was missing. Nothing was <strong>published</strong>. A coordinator could show two owners two different books, and a program that pays people out had nothing to check a payout against. InferHub 3.143 adds that.</p>

<h2>One line per period</h2>
<pre><code>"Community": { "Enabled": true, "Statements": { "Enabled": true, "PeriodHours": 24 } }</code></pre>
<p>When a period ends, the coordinator signs one statement of its whole book. It names the last entry written before the end and that entry's hash, which fixes every entry before it. It also carries the root of a tree built over every account: what each one has, and all it has withdrawn. The statement is the same for everyone who asks. If two owners compare the one hash they were each given, two books cannot hide.</p>
<p>Each account can ask for its own line and the few hashes that lead from it to the root. Its owner proves who they are with the token their node already makes, signed by the account's key. With those, anyone can check that a balance was in the signed book, with no coordinator involved. The repository has a short Python script that does exactly that. It checks the signatures, a line, and a whole book file against its statements.</p>

<h2>Paying out, written back</h2>
<p>An operator who pays people writes the payout back to the book. It moves points from the account to one called <em>settled</em>, never more than the account has available. The number of that entry is what the paying program keeps. That is the socket a currency would plug into later. The currency itself is a separate project on other technology. InferHub never talks to a chain or a wallet, and points are still not money.</p>

<h2>Hard to rewrite quietly</h2>
<p>Statements are kept beside the book, and every start checks each one against it. If someone puts back an older copy of the book, the coordinator will not start, and it says which statement no longer matches. On the published image we did exactly that: the coordinator refused to start, naming statement 1 and the entry the book no longer had.</p>

<h2>The verification day</h2>
<p>This was the last phase of the community track. So on the same day we ran the checks of every phase in it, 175 to 181, again on the published 3.143.0 images. Machines that join with their owner's agreement and earn points. A door for strangers, and receipts. Points that pay for work. Checks that catch a cheating machine. Work spread so that no machine gets more than its share. Names kept at home. The ends of a split model kept on your own node. All of them passed.</p>
<p>One known gap showed up again. The small model that finds names in a request missed one person's name, which then went out as it was written. Any model that finds names can miss some. The topic of a request is never hidden either.</p>

<h2>Not established</h2>
<ul>
<li>No contract reads these statements yet. They have the shape such a contract needs, and nothing more was tried.</li>
<li>A statement holds the coordinator to what it signed for whoever saw it. Catching two different lists still needs two owners to compare.</li>
<li>A statement proves what was written in the book, not that the work was checked well.</li>
</ul>
<p>The release is on <a href="https://github.com/Dev-Art-Solutions/InferHub/releases/tag/v3.143.0">GitHub</a>, and the settings are described on <a href="https://inferhub.devart.solutions/#idocs_community_statements">the InferHub site</a>.</p>
