# InferHub v3.151.0: one long clip, many machines

Phase 190, the fifth of the video track. An edit took at most the model's longest clip, 5 s on `wan-vace-1.3b`, and a
longer one was refused "or cut it first". With `Images:Video:Segments` on, the hub now cuts a long restyle or inpaint into
overlapping segments, sends each to any machine that has the model, and joins them on one machine. A machine lost in the
middle costs its segment, not the clip.

## What changed

- **`Images:Video:Segments`** on the hub (`Enabled` false, `MaxSegments` 24, `MaxAttempts` 2). Off, nothing changes.
- **A node plans the cut.** A `POST /v1/videos/edits` restyle or inpaint without `seconds` first goes to a node with the
  model as a plan: the clip is probed (no frame decoded, no model loaded), and the answer is 5-second segments overlapping
  by 8 frames, the last one moved back to end on the clip's last frame. A clip that fits in one piece is then sent exactly
  as v3.150 sent it. The plan also refuses whatever a segment would refuse (a wrong-size mask, a clip past `MaxSegments`),
  so nothing is rendered for a request that would fail.
- **Each segment is a job of its own**, placed by the same walk as every picture and clip, on any free node with the
  model. Every segment carries the same seed (the caller's, or one drawn once), size and steps. It is rendered picture
  only.
- **One node joins them.** Each segment is first given the colours of the one before it, measured over the frames they
  share; each overlap is then crossfaded, and the source's sound is laid over the whole clip.
- **A lost node costs its segment.** A segment (or the plan, or the join) whose node disappeared waits again, up to
  `MaxAttempts` sends in all. A worker's refusal is not sent again. This amends 47 D7 for segments only.
- **Billed once**: the megapixel-steps of the segments that came back, and the joined clip's seconds. The lost attempt
  is not on the bill.
- **Segments wait in their clip's place in the line**, by class and arrival, so a picture of a higher class starts at the
  next segment boundary. A cancel asks every running segment to stop and sends none of the rest. Progress is the
  segments' steps summed, and does not go back when one is sent again.
- Recipes have one new field, `segmentOverlap` (frames, default 8).
- Not cut: an explicit `seconds` (edit the start), any extension (each piece would start from the one before, a chain),
  clips from text, and anything on a solo node.

## Upgrading

Nothing changes for a hub that does not set `Images:Video:Segments:Enabled`. `/v1/videos/edits` and the payload a worker
receives are v3.150's byte for byte. The plan and join operations need this release's `:diffusion` image: an older worker
refuses `operation: "plan"` as an unknown operation, and the clip fails with that message.

## Found by running it

- **The two segments came back in two palettes.** The first clip, 9 s, was restyled in two 81-frame segments with one
  seed and one prompt. The motion carried across the join: the boat stayed where it was, moving the same way. But segment
  0 came back warm amber and segment 1 cold blue with amber reflections, from a source that is blue throughout. The
  crossfade made it a half-second dissolve between two looks. The join now matches each segment's colours (a gain and a
  bias per channel, from the shared frames' mean and spread) to the segment before. The second clip, 4 s in three
  segments, kept one palette from start to end.
- **The shapes still differ.** The model draws the boat a little differently in each window. In the overlap that shows as
  a brief double outline. A longer overlap makes the dissolve slower; it does not make the two drawings agree.
- **A segment sent again waited for ever when the only node came back.** The node was killed two thirds into segment 1.
  The hub logged the loss and put the segment back, and the node reconnected a minute later. Nothing was sent: the
  sweeper woke the queue only for queued jobs, and a clip whose segment waits is running. A short job was submitted and
  cancelled to wake it on the rig. Fixed (the sweep also wakes it for a waiting segment) and covered by a test that fails
  without the fix.
- **The plan dropped the clip's last frame.** The frame count was floored from the container's duration: 9.06 s × 16 fps
  gave 144 of the 145 frames. It is rounded now, and one frame too many is within the two a segment may be padded by.
- **A short clip's last segment reaches over two others.** With 33-frame segments over 64 frames the plan gives 0, 25 and
  31, so frames 31–32 are in all three, and the join mixed only the outer two. Each covering segment is now weighed by
  its distance to its own nearest edge. For two segments that is exactly the old crossfade. This was seen in the plan,
  not in a clip, and the three-way mix was not run on the card.

## Tests

`VideoSegmentContractTests` (Shared, 6): a plan that covers the clip is read with its segments in order; a gap, out of
order, short of the end, not starting at 0, no segments and not a plan are each refused; a whole plan needs no segments;
the plan request carries the caller's fields, the edit it plans and the ceiling; every segment has the plan's size, its
own window and the one seed, and the caller's payload is untouched; the join carries the timeline, no prompt, each
segment under its index and then the source. `VideoSegmentWorkerTests` (Node, 7, the shipped worker with stand-ins): the
cut at 81, 89, 90, 145, 209 and every 7th length up to 700 covers each frame with each segment starting inside the one
before; the ceiling and an overlap as long as a segment refused; the plan loads no model and refuses a bad mask first;
a segment reads its window with no sound and the shared seed; two frames short is padded and three is refused before
the load; the crossfade is linear and a three-way overlap changes by at most a fifth a frame; the colour match recovers
a contrast of 0.8 and +40; the join puts three differently coloured segments in the first one's colours (within 2) and
lays the sound. `VideoSegmentTests` (Mesh, 6, a real hub, real nodes, real child processes): two nodes each take a
segment and the bill says two segments; a node taken away mid-segment costs one re-send and the bill still says two; a
segment sent again waits for a node that joins later and is placed by the sweep alone (fails without the fix); a cancel
stops the running segments and meters nothing; a fitting clip is sent whole, an explicit `seconds` is never planned, and
with segments off nothing is planned; the ceiling and a bad mask are refused by the plan before any segment.

Whole slice, with the Python tests on: Shared 702 passed; Coordinator 1455 passed, 59 skipped (Postgres and Qdrant gated);
Node 903 passed, 3 skipped, and the two `ChatGptBackendTests` that fail only on this box (the test bin picks up the
coordinator's `appsettings.json`); Mesh 685 passed, 3 skipped, and `ToolUploadTests.TheNodeEnforcesItsOwnCeiling…` failed
once under the full run's load — it passed three times alone and in the full run before (686 of 686).

## Checked live, from source

A hub and a meshed node built from this tree, the diffusion worker from this tree, one RTX 3090 Ti; about 2 GB of the
card held by other programs.

| | Clip | Segments | Wall | Peak on the card | Looked at |
|---|---|---|---|---|---|
| restyle, 9 s with a 440 Hz track | 144 frames (before the rounding fix) | 2 × 81 (0 and 63: one overlap of 18 frames) | 1 836 s | 17 329 MiB | Segment 0: load 31.6 s, generate 669 s. The node killed at 68%, started again; segment 1 sent again (after the wake), generate 694 s; join 1.9 s; billed 1 940.9 megapixel-steps = two segments. Two palettes, see above. Sound track present |
| restyle, 4 s, a rig-only recipe with 2 s segments | 64 frames | 3 × 33 (0, 25, 31) | 596 s | 16 125 MiB | 196, 194, 184 s; join 2.5 s; billed 1 186.1 = three segments. One palette; a brief double outline of the boat in the overlaps. Sound track present |

## Checked on the published image

`ghcr.io/dev-art-solutions/inferhub-coordinator:3.151.0` and `inferhub-node:3.151.0-diffusion` (digest
`sha256:ae20a3d3…`) were pulled, both with revision label `bf315d2`, and run in Docker on one network: the
hub with `Images:Video:Segments:Enabled=true`, and a meshed node on the RTX 3090 Ti with the weights mounted,
downloads off, and a test recipe whose longest clip is 2 seconds.

- The node offered `video editing: wan-vace-1.3b` from the mounted recipe.
- A 4-second restyle of the paper-boat clip with a test tone was planned on the node as **3 segments of up to
  33 frames over 64, overlap 8** (starts 0, 25, 31, so frames 31–32 are in all three). All three segments came back
  and were joined: 635 s in all, a peak of 16 140 MiB on the card. The answer was 832x480, 16 fps, 4.00 s, with
  the AAC track.
- Watched: one palette across all three segments, the boat's motion continuous through both joins and the
  three-way overlap. The boat has a doubled outline through the overlap frames, the shape difference already
  named above.
- The prompt did not appear in either container's log.

The containers, the network and both images were removed afterwards.

## What was not established

- **No speed figure.** One card here. Two nodes over one card prove the segments travel and a loss is survived, not that
  a clip is faster. The second NVIDIA machine is still the roadmap's open ask.
- **The three-way blend was not rendered.** It is unit-tested; the live three-segment clip ran before it.
- **The seam on fast or detailed motion** was not tried: both clips are one slow scene.
- **Several nodes at once on real cards** were not run; the Mesh suite runs two and three echo nodes.
