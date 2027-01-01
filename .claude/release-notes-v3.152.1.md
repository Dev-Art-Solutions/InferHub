# InferHub v3.152.1: lip sync, with the mouth sharpened if the owner asks

A follow-up to phase 191. MuseTalk draws the face at 256×256 and passes it through the SD VAE, so on v3.152.0 the mouth,
the teeth and the beard around them came back soft next to the rest of the frame. This release adds one node key that
sharpens them, and leaves the default exactly as it was.

## What changed

- **`Tools:Image:LipSync:Sharpen`**, a number from 0 to 1, **0 by default, and 0 is off**. Above 0 each generated face
  goes through **GFPGAN v1.4** (Apache-2.0) at 512×512 before it is pasted back. The key sets how much of GFPGAN's face
  is mixed over MuseTalk's. 0.7 is sharp and keeps some of the beard's own texture. 1 is GFPGAN's face alone.
- **Off means nothing changes.** The restorer is not downloaded, not loaded and not run. With the key at 0, the
  169-frame test clip came out **byte for byte** the file v3.152.0 made.
- **On is fetched like every other part of the recipe.** `musetalk-1.5` gains a `sharpen` component: a Hugging Face
  mirror of TencentARC's release file, pinned by revision and checked against its sha256 before use. On a sealed node
  it therefore comes through the hub's relay like every other weight. Turning the key on makes the recipe fetch again,
  so the first request does not fail for a missing file. That needs `Tools:AllowModelDownload`, or the file already in
  the cache.
- **Stored noise, not fresh noise.** GFPGAN's decoder adds noise. Here it uses the noise saved in the checkpoint, so
  every frame gets the same noise and the video does not shimmer.
- **No new package.** The model architecture (about 250 lines of torch) is copied into `python/tools/lipsync_gfpgan.py`
  under its Apache-2.0 header. It gave output identical to the `spandrel` library's on the same input (difference 0.0),
  so `spandrel` was not added. Both Dockerfiles import the module and build the model at build time.
- An out-of-range value (7, −0.1, NaN) stops the node at boot, naming the key. It is not rounded to a value the owner
  did not choose. The worker reads anything it cannot parse as off.

## Measured

On the RTX 3090 Ti, with the phase-191 test clip (480×832, 16 fps, 169 frames, a 10.6 s voice), through the shipped
`lipsync.py`:

| | off (the default) | Sharpen = 0.7 |
|---|---|---|
| render time | 16.2 s | 22.5 s (+39%) |
| peak VRAM | 2,970 MiB | 3,305 MiB (+335 MiB) |
| lip opening vs voice loudness | r = 0.48 | r = 0.49 |

The mouth, teeth and beard are visibly sharp, and the colour stays natural. A first experiment fed GFPGAN values in
[0, 1] rather than [−1, 1] and darkened the lips. The shipped code uses [−1, 1], GFPGAN's own range.

## Checked on the published image

I pulled `inferhub-coordinator:3.152.1` and `inferhub-node:3.152.1-diffusion`. The image's revision label is `963f7b1`.
I ran them in Docker on the same card with `Tools:Image:LipSync:Sharpen=0.7`, the weights mounted and a recipe
directory holding only `musetalk-1.5`:

- **The fetch ran again, as designed.** The `-sharpen` readiness marker was missing, so the node fetched the recipe
  again (GFPGAN was already in the cache), proved it and then offered `musetalk-1.5`. The two markers now sit side by
  side.
- **The request through the hub:**
  - The load took 29.9 s and the log says `sharpened at 0.7`.
  - 169 of 169 frames had a face, in 23.3 s.
  - The file has the voice (AAC) and the AI mark (`comment`, `ai_generated=true`).
- **It matches the run from source.** The answer differs from the source run by 0.83/255 per pixel on average. In the
  mouth region it differs from the unsharpened answer by 3.7/255, so the pass ran.
- **Sync is unchanged:** lip opening vs voice loudness, r = 0.492.
- **Docker was cleaned afterwards:** containers, network and both pulled images.

## Tests

- `LipSyncWorkerTests` (Node, 2 new):
  - The restorer is absent from the components until the key is set. Values that are not numbers, are 0, or lie
    outside (0, 1] stay off.
  - Every file it fetches has a pinned sha256, and the prefetch command names it.
  - The readiness marker changes, so the fetch runs again.
  - A recipe without a `sharpen` section ignores the key.
  - The blend is exact at 0, 1 and 0.7, and clips at 255.
  - The node states the key to the worker in invariant culture and refuses 7, −0.1 and NaN at boot.
- **Mutation:** fetching the restorer whenever the recipe names it, without checking the key, turns the test red.
- **Full suite:**

  | Project | Passed | Skipped |
  |---|---|---|
  | Shared | 714 | 0 |
  | Node | 917 | 3 |
  | Coordinator | 1455 | 59 |
  | Mesh | 690 | 3 |
  | Desktop | 36 | 0 |

  On the first run one Coordinator test, `TextJobTests.WithNoQueueTimeA503IsTheJobsFailure`, failed; it touches nothing
  this release changed, and it passed on the rerun.

## What was not established

- **Whether sharpening flickers at all.** Measured as the mouth's frame-to-frame change, it rose from 4.4 to 5.8 grey
  levels. Part of that is detail that is now there to move, and part may be shimmer. None was visible on the test clip,
  but only one clip was watched.
- **Whether GFPGAN keeps a real person's likeness.** It draws the face it expects, and the test face is synthetic. This
  is why the key is off by default, and why 0.7 rather than 1 is the suggested value.
- A real face, side views, several faces, and the CPU path (GFPGAN at 512 in fp32 on a CPU will be slow) are as untested
  as they were in v3.152.0.
- The GFPGAN file comes from a mirror because TencentARC publishes it only as a GitHub release asset. The sha256 is the
  one the original file has, checked against a copy downloaded from TencentARC's release.
