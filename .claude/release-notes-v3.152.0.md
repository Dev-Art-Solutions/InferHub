# InferHub v3.152.0: lip sync — a clip and a voice in, the mouth following the voice

Phase 191, the sixth of the video track. Nothing here could move a mouth: the video routes took a prompt, a picture or a
clip, and never a voice. `POST /v1/videos/lipsync` takes a clip of somebody talking and a voice, and returns the same
clip, as long as the voice, with the mouth following the words and the voice under it. It is off until the owner turns
it on, every request has to state consent, and every answer is marked as made by AI.

## What changed

- **`POST /v1/videos/lipsync`** on the hub and on a solo node: multipart, the clip in `video`, the voice in `audio`,
  `model`, `consent=true`. The answer is a `video` object on the same job surface as every clip (poll, fetch once,
  cancel). A JSON body, a missing part, a prompt and a missing or false `consent` are 400s that name the field.
- **A new capability kind, `lipsync`**, declared by the diffusion worker in a fifth frame (empty included), and a new
  recipe, **`musetalk-1.5`** (TMElyralab/MuseTalk 1.5, MIT code and weights): one UNet pass per frame at timestep 0, the
  SD VAE, Whisper-tiny for the voice, DWPose (ONNX) for the face and BiSeNet for the jaw mask. Every file is pinned by
  revision and checked against its sha256 before the recipe is declared.
- **Ported, not wrapped.** Upstream pins torch 2.0, diffusers 0.30, mmpose and mmcv. The model was rebuilt from its
  pieces on the `:diffusion` image's own pins (torch 2.9.1, diffusers 0.44, transformers 5), so there is **no new image**.
  `requirements-diffusion.txt` gains `onnxruntime==1.28.0` (the pin `:tools` already has) and
  `opencv-python-headless==5.1.0.95`; both Dockerfiles assert them at build time and construct the face parser.
- **Two opt-ins on the node.** `Tools:Image:LipSync:Enabled` (false) and the licence id `musetalk` in
  `Tools:Image:AcceptedLicenses`: the code and weights are MIT, the training data's commercial terms are the operator's to
  read. Without both the recipe is not offered, and a solo caller naming it is refused naming the key.
- **The answer is as long as the voice.** A shorter clip is looped forwards and backwards (no jump cut), a longer one is
  cut where the voice ends. Refused before the model loads: more than 120 s of voice, a frame over 1920×1080, a clip with
  more frames than 3 GiB of decoded frames, a voice shorter than one frame. A clip with no face at all is refused after
  the face pass; a frame with no face is the clip's own, is not billed, and the answer warns how many.
- **Marked as made by AI**: `comment`, `description` and `ai_generated=true` in the mp4's metadata, on every answer and
  every segment.
- **Segments.** With `Images:Video:Segments` on the hub, a long voice is planned by a node into pieces of 250 frames that
  meet end to end (no overlap, no blend), each placed like 190's segments, and joined with ffmpeg's concat and the voice
  laid once. The hub's segmented clip now takes any `ISegmentableClip`, not only a video edit.
- **Billed** on one step per frame with a face (`denoisedFrames`) at the clip's size, and the clip's seconds.

## Upgrading

Nothing changes for a node that does not set `Tools:Image:LipSync:Enabled`: no recipe is offered, the new route answers
503 or 404 like any capability nobody provides, and every other payload and route is v3.151's. To use it, run this
release's `:diffusion` (or `:all`) image, set both keys on the node, and let it fetch about 3.5 GB of weights (or
pre-fetch them with the `huggingface-cli` line the node logs). The manifest must name the `lipsync` kind; the bundled one
does.

## Found by running it

- **A bare `import lipsync` broke every worker test.** Run as a script, the worker's own directory is on the path;
  loaded through `importlib` (every Node test of the worker) it is not, and all 19 video-worker tests failed with
  `ModuleNotFoundError`. The worker now puts its own directory on the path before importing the module.
- **The join was refused for want of consent.** The first segmented run failed at 80%: the join payload carried only the
  timeline, and the worker refuses any lip-sync payload without `consent`. The join now carries the request's consent,
  because it is the step that lays the voice under the face.
- **The first request after a node declared lip sync got a 404.** The node's re-declaration reached the hub a moment
  after the request did. That is how every late-declared recipe behaves (the hub knows what it has been told); a second
  request a few seconds later went through.

## Tests

`LipSyncContractTests` (Shared, 11): a clip and a voice with consent become a lip-sync job under the roles `video` and
`audio`; a missing, empty, false, "no" or "maybe" consent is refused saying why; "TRUE", "yes" and "1" are accepted; a
missing model, clip or voice is refused by name and a prompt is refused, not ignored; the JSON refusal names both parts
and consent; the plan, each segment and the join carry consent, the segments meet end to end, and the join lays the
voice. `LipSyncWorkerTests` (Node, 5, the shipped worker and `lipsync.py` with stand-ins for ffmpeg and the model): the
recipe is offered only with the flag and the licence and is declared under `lipsync` alone, and not at all without an
encoder; the flag and consent are checked before anything is read or loaded; the answer is the voice's length, the clip
loops forwards and back, a faceless source frame is not billed and is warned about, and a whole answer is muxed; the plan
is 250-frame pieces with no overlap, the ceiling is refused, a window off the timeline is refused before the load, and a
segment is picture only; a long voice, a large frame, a voice shorter than a frame, a clip with no face and a clip too long
to hold are each refused by name. Two mutations (the flag gate and the consent check removed) each turn the matching
test red. `LipSyncTests` (Mesh, 4, a real hub, real nodes, real child processes): a clip and a voice come back as one clip
as long as the voice, fetched once, billed 832×480×32×1; a ten-second voice is cut into four segments on two nodes and
every frame is billed once; JSON, no consent, a prompt and a model of another kind are refused before anything is
queued; a solo node syncs a clip and refuses in the hub's words.

Whole slice, with the Python tests on: Shared 714 passed; Coordinator 1455 passed, 59 skipped (Postgres and Qdrant gated);
Node 910 passed, 3 skipped; Mesh 690 passed, 3 skipped.

## Checked live, from source

A hub and a meshed node built from this tree, the diffusion worker from this tree, one RTX 3090 Ti. The clip: a 480×832,
16 fps, 5.06 s portrait of a grey-haired, bearded man made by `wan-t2v-1.3b`. The voice: 10.6 s of Windows' built-in
"Microsoft David" reading two sentences.

| | Frames | Wall | Card | Looked at, measured |
|---|---|---|---|---|
| whole, through the hub | 169 (the clip looped), all with a face | 22 s from submit to done (load 5.3 s warm, generate 16.0 s) | load 1 928 MiB, peak 2 970 MiB (cold run: load 11 s) | The mouth opens on the words with teeth showing and closes in the pauses; no seam around the mouth; the beard and chin slightly softer than the rest. Inner-lip opening against the voice's loudness: **r = 0.48** at zero shift (0.36 at one frame); quiet frames 0.011, loud 0.037. The same measure on the looped clip without lip sync: r = 0.05 |
| three segments (a rig recipe with 60-frame pieces) | 60 + 60 + 49, joined into 169 | 33 s | — | Within about 1/255 a pixel of the whole render on every frame (max 1.12, mean 0.75 of 255), no step at frames 59/60 or 119/120; the same sync figures |

Both answers carried the AAC voice, 10.56 s, and the AI mark in `comment`, `description` and `ai_generated`.

## Checked on the published image

`ghcr.io/dev-art-solutions/inferhub-coordinator:3.152.0` (digest `sha256:61956736…`) and
`inferhub-node:3.152.0-diffusion` (digest `sha256:0d1fee3e…`) were pulled, both with revision label `a2a160c`, and run in
Docker on one network: the hub with segments on and a client key, a meshed node on the RTX 3090 Ti with lip sync on, the
`musetalk` licence accepted and the weights mounted.

- The image's own `musetalk-1.5.json` was byte-identical to the one the rig used; the node verified the weights and
  offered `lip sync: musetalk-1.5` under CUDA.
- The same clip and voice through the hub: 169 frames, all with a face, load 30.0 s (cold, in the container), generate
  15.9 s, 46 s from submit to done. The answer: 480×832, 16 fps, 10.56 s, AAC voice, `ai_generated=true`.
- Against the Windows run from source: within about 1/255 a pixel on every frame (max 0.99, mean 0.76 of 255). The sync
  measure: r = 0.474 at zero shift; quiet frames 0.010, loud 0.037.
- A request without `consent` was a 400. Neither filename appeared in the hub's log.
- **Found while checking:** with `Tools:AllowModelDownload=true` and the image's whole catalogue, the node starts fetching
  every other recipe's weights too. That is the documented behaviour of that key, not a lip-sync bug, but it is the wrong
  setting for a check: the node was stopped after a few seconds and restarted with a recipe directory holding only
  `musetalk-1.5`, and the partial download was deleted.

The containers, the network and both images were removed afterwards.

## What was not established

- **Whether the AI mark satisfies the EU AI Act.** Its article on deepfakes asks for AI-made content to be disclosed; a
  metadata label that a re-encode removes may or may not be what a regulator expects. This is a question for a lawyer,
  and this release claims nothing about compliance.
- **Consent is a statement, not a check.** The server cannot know who is in the clip or whether they agreed.
- **A real person and a real voice.** The face was made by a model and the voice by a text-to-speech engine. A side view,
  several faces, glasses, a hand over the mouth, and accents were not tried.
- **Quality past "plausible".** The sync was measured on one clip and watched by one person. The lower face is worked at
  256×256, so a large face loses some detail there (the beard came back softer).
- **The training data's terms.** MuseTalk was trained on data (HDTF among it) whose commercial terms are the operator's
  to read; that is why the licence is a separate grant.
- **Not an image of its own**, unlike the track's plan: the port made a sixth image unnecessary. If a later model needs a
  stack the `:diffusion` image cannot hold, that is its own phase.
- **The CPU path** was not run (the model is declared for a card; it is not `cpuViable`).
