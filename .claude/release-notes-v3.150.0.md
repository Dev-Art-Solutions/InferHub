# InferHub v3.150.0: a clip in, a clip out — restyled, edited under a mask, or extended

Phase 189, the fourth of the video track. Every clip this fleet made started from text or a picture. This release takes a
clip in: OpenAI's own `POST /v1/videos/edits` and `POST /v1/videos/extensions`, with the clip sent as a file, on one new
model, `wan-vace-1.3b`. Every operation was run on a 3090 Ti and every clip was watched before this was written.

## What changed

- **`POST /v1/videos/edits`** takes `multipart/form-data`: `model`, `prompt`, the clip in a `video` part, and optionally a
  `mask` picture. With no mask it is a **restyle**: the same motion, a new look. With a mask it is an **inpaint**: only
  what the mask selects is redrawn. The mask uses OpenAI's convention (transparent means redraw), and
  `X-InferHub-Mask-Convention: luminance` takes a white-means-redraw mask instead.
- **`POST /v1/videos/extensions`** takes the clip and `seconds` (4 on this model). The answer is the **whole clip with four new
  seconds after it**.
- Both answer with an ordinary video object: poll it, fetch `/content` once, as with any clip, on a hub and on a solo node.
- **OpenAI's `{"video": {"id": …}}` is a `400` that says to send the file.** This hub hands a finished clip out once and keeps
  none, so there is no stored clip to edit by id.
- **`wan-vace-1.3b`** (Wan 2.1 VACE 1.3B, Apache-2.0, ~19 GB to download): 832×480 or 480×832, 16 fps, edits of 2–5 s,
  extensions of +4 s, text encoder off the card (`cpuOffload`), ~15.5 GB measured.
- **A new capability kind, `video-edit`**, beside `video`. A model that edits clips is never sent a text-to-video request, and
  `Node:Capabilities:Disabled` can turn either off. The diffusion manifest names it.
- **The clip is read on the node** by the ffmpeg the image already carries: picked by time at the model's 16 fps (a 30 fps
  phone clip is not slowed down), centre-cropped to the model's shape and scaled. A source longer than 5 s is refused unless
  `seconds` says how much of its start to edit. **The source's sound is kept** under the new picture.
- **An extension is billed for the frames the model denoised** (81: the last second of the source and the four new ones), not
  for the 145 it returns.
- Recipes have four new fields: `restyle`, `inpaint`, `extend` in `operations`, `extensions`, and `restyleConditioning`.

## Upgrading

Nothing changes for a deployment that does not use the new routes. `POST /v1/videos` and its payload to the worker are
v3.149's byte for byte. A node offers `video-edit` only with `wan-vace-1.3b`'s weights on it and the `:diffusion` image of
this release. An older worker never declares the kind, so the hub never routes an edit to it.

## Found by running it

- **At full strength VACE copies the clip.** The first restyle came back as the source with its colours pushed, motion and
  style both kept. A 2-second clip was rendered five ways and watched. A Sobel edge map gave glowing contours, and grey
  frames gave the source back recoloured. The source frames at 0.5 changed the palette and the texture and kept the dragon
  whole. At 0.4 its tail became a flower, and at 0.3 its wings turned to smoke. `restyleConditioning: 0.5` is in the recipe,
  for restyle only.
- **The model fills a selection; it does not add to it.** A mask over a stream came back as more water and a mask over a
  flowered bank as grass, both seamless, with the rest of every frame unchanged. Lava in the stream and a campfire on the
  bank never appeared (three tries, guidance 5 and 8). The docs say to use it to remove or replace with background.
- **Resident, the card filled.** The first restyle peaked at 23.5 GB, the edge of a 24 GB card. With the text encoder off the
  card it peaked at 16.0 GB in the same 705 s. A test script with everything resident and no VAE tiling ran 20 minutes at
  100% and 181 W for 33 frames, without an error. That is how Windows behaves when it spills into shared memory.

## Tests

`VideoEditContractTests` (Shared, 14): a form without a mask parses as a restyle and with one as an inpaint, both parts under
their roles; an extension needs `seconds` and refuses a mask by naming the other route; what the caller did not name is absent
from the payload; each bad field refused naming itself; the JSON refusal's sentence; both video kinds count as video; an
extension metered on 81 denoised frames, not 145 returned. `VideoEditWorkerTests` (Node, 7, the shipped worker with a stand-in
torch and pipeline): the recipe declared under `video-edit` and not `video`, and under neither when the node cannot encode;
an extension window off the 4k+1 grid withdrawn; the inpaint's selection grey in every frame, the mask two colours and
cropped like the frames; a mask of another size or without alpha refused before the load; the extension's last 17 frames
kept, 64 grey, the stitched 145 back with `denoisedFrames` 81; an unoffered extension, a source too short, a source over 60 s,
and a source longer than every offer without `seconds`, all refused before the load. A mutation that stitched the context
frames twice turned the extension test red. `VideoEditTests` (Mesh, 6): restyle, inpaint (a wrong-size and an opaque mask as
the worker's refusals) and extension through a real hub, node and child process, with the clip one the echo worker made a
moment earlier; the extension metered on 81 frames and 9.06 s; JSON, a missing clip, a mask on an extension and a text-only
model refused at the edge with nothing queued; neither the prompt nor the caller's filenames in the logs; a solo node answers
both routes and refuses JSON in the hub's words.

Whole slice, with the Python tests on: Shared 696 passed; Coordinator 1455 passed, 59 skipped (Postgres and Qdrant gated);
Node 898 passed, 3 skipped; Mesh 680 passed, 3 skipped.

## Checked live, from source

A solo node built from this commit, with the diffusion worker from this tree, on the 3090 Ti; about 0.9 GB of the card held by
other programs during each run.

| | Clip | Wall | Peak on the card | Looked at |
|---|---|---|---|---|
| restyle, 5 s | 81 frames, 832×480 | 705 s (generate 688 s) | 16 054 MiB | The dragon on its coins by the stream, the same wing beats and head movement, in heavy saturated paint, the same dragon in every frame. The prompt asked for watercolour |
| inpaint, 5 s, the stream masked | 81 frames | 682 s | 15 965 MiB | The masked part of the stream is new water, joined with no seam; everything outside it unchanged. The prompt asked for lava |
| extend, +4 s | 145 frames, 9.06 s (81 + 64) | 697 s (generate 693 s) | 16 016 MiB | A paper boat on wet cobblestones at night. Frame 80 (source) to 81 (new) shows no join; the light and the street carry on; the boat comes back towards the camera and changes shape |
| inpaint, 2 s, a flowered bank masked | 33 frames | 190 s | 14 419 MiB | The flowers are gone, grass in their place. The prompt asked for a campfire; with guidance 8 and another seed it did not appear either |
| restyle, 2 s, a source with a 440 Hz tone | 33 frames, AAC 44.1 kHz mono | 189 s | 14 779 MiB | The night street turned warm green; the sound track is there under the new picture |

## Checked on the published image

`ghcr.io/dev-art-solutions/inferhub-node:3.150.0-diffusion` was pulled (digest `sha256:8969cbd5…`, revision
label `4ea0dc2`) and run as a solo node on the RTX 3090 Ti, with the weights mounted and downloads off.

- The worker declared `video editing: wan-vace-1.3b` from the image's own recipe, and every recipe without
  weights was withheld by name.
- A 2-second restyle of a paper-boat clip with a 440 Hz tone, sent to `POST /v1/videos/edits`, completed in
  269 s with a peak of 14 940 MiB on the card. The answer was 832x480, 16 fps, 2.06 s. The water and the
  background were repainted, the boat kept its shape and motion, and the AAC sound track was still there.
- The prompt did not appear in the container's log.

The container and the image were removed afterwards.

## Not established

- **The 14B VACE**, and a model that adds an object under a mask. The 1.3B removes and fills; nothing here draws a new thing
  into a clip.
- **A moving mask.** One picture masks every frame.
- **A portrait source** (480×832) was not run.
- **Long extensions.** Over four new seconds a paper boat changed shape. Chaining extensions was not tried.
- **The sound was not listened to.** Its presence was checked (a 440 Hz tone, AAC under the new picture), not its quality.
- Speed on a second machine.
