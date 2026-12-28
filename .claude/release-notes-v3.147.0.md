# InferHub v3.147.0: a queue for pictures and clips that knows what is urgent

Phase 186, the first of the video track. The coordinator keeps one queue for pictures, edits and clips, and gives each node one of
them at a time. That queue stopped at the first job it could not start: a clip waiting for the one machine with its model held back
every picture behind it, even with another machine idle. And it did not know the priority classes that chat has had since 3.86.

## What changed

- **A job that cannot start no longer stops the ones behind it.** It is stepped over, and it loses nothing: whatever starts behind
  it runs on a machine it could not have used. When a machine frees up, the queue is read from the front again.
- **Every free machine is used.** The queue used to ask about at most two busy machines and then give up, so a third, idle one could
  be missed when it ranked below them.
- **A machine that joins or comes back takes waiting work** within about five seconds. Before, a waiting job started only when some
  other picture or clip was submitted, finished or was cancelled. A job submitted while the queue was being read could be missed the
  same way.
- **With `Priority:Enabled`, pictures and clips go by class:** essential, normal, background, in order of arrival inside a class. The
  class is the client's (`Auth:Clients[].Priority`); `X-InferHub-Priority` lowers it for one request and never raises it.
  - A running job is never stopped.
  - A job overtaken for `Priority:MediaMaxOvertakenSeconds` (new, 1800) goes before every class.
  - `Images:Jobs:MaxQueueDepth` counts only jobs of the same class or a higher one, so background work cannot fill the queue for
    essential work. The queue can then hold up to three times that number.
  - `Priority:ReserveSlots` does not apply here: with one card, a reserve would mean background pictures never run.
- **You can see it.** `queuePosition` follows the new order. `priority` is in `GET /api/images/jobs` and `GET /api/videos/jobs`, and
  the audit trail and `inferhub_priority_*` count pictures and clips, all only while `Priority:Enabled`.

## Upgrading

Nothing to configure. With priorities off the queue is still in order of arrival; the difference is that a job which cannot start no
longer holds the rest. If `Priority:Enabled` is already on, pictures and clips start to follow the classes with this version.

## Tests

`MediaQueueTests` (9, the real router), two cases in `ImageJobRetentionTests`, one over HTTP in `ImageJobTests`. Four of the old
behaviours were put back one at a time, and each made at least one of them fail. Whole suite: 3653 passed, 83 skipped (gated),
0 failed; two `ChatGptBackendTests` first failed on this machine because of a stale `appsettings.json` in the build output and passed
with the right one.

## Checked live, from source

A coordinator and three nodes as separate processes, with the test suite's stand-in for a picture and video model (it takes real
time per step and draws nothing). A picture behind a blocked clip, a node that joins, a queue full of background work, the header
both ways, the order in which four jobs ran, a clip in the same queue, the metrics: 11/11 in under half a minute. The same script
against v3.146.0 built from its tag: 5/11.

## Checked on the published images

`inferhub-coordinator:3.147.0` and `inferhub-node:3.147.0` carry the commit of the tag. Their application files, run as processes on
Windows rather than in containers, passed the same script: 11/11.

## Not established

- No real model was run: this version changes when a job starts, not how it is made.
- The third idle machine was checked by a test with the real router, not live.
- `Priority:MediaMaxOvertakenSeconds` was checked by a test with a clock that moves by hand, not by waiting.

Tools and audio still have no class. A node with no coordinator has one client and one line, unchanged.
