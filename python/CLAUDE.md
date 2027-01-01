# python/ — agent context

**Scope: `python/`.** The tool workers the node spawns as child processes, the protocol reference
library, and the image recipe catalogue.

> **Read the root `CLAUDE.md` first**, then `src/InferHub.Node/CLAUDE.md` phase 41 — **the node
> speaks a process protocol, not Python**, and nothing on the .NET side knows this directory
> exists. A worker written in Go or a shell script wrapping `ffmpeg` is exactly as valid; Python is
> simply where `faster-whisper`, `piper` and `diffusers` live.

**None of this is a `PackageReference` and none of it is in any `.csproj`** — it is a `pip install`
in one Dockerfile, in the same category as phase-39's `curl` of an Ollama tarball. Rule 5 depends
on that staying true.

## Where the detail already lives

Two files in this directory are the real reference and are longer than this one:
`inferhub_worker/__init__.py` (the protocol, with the three rules a worker author needs) and
`recipes/README.md` (every recipe field, and why each exists). This file holds the decisions the
.NET side and the workers **share**.

## Related context

- The runtime that spawns these: `src/InferHub.Node/CLAUDE.md`
- The conventions this worker applies: `src/InferHub.Shared/CLAUDE.md` (50 D2 names them here)

## Decisions recorded here

### Phase 49 (qwen-360-diffusion: adapters and 360° panoramas) — also load-bearing

**The model this whole track was asked for, and it needed four things phase 48 did not have:** an
adapter stack in the recipe format, a projection that survives to the client, a 2:1 refusal that says
why, and a seam number nobody repairs.

**D1 — Adapters are a recipe field, and a recipe with adapters is a distinct model id.**
`adapters[]` carries a repo, its **own pinned revision**, a `weightFile`, a scale and its own
licence — a permissive base with a non-permissive LoRA on it is not a permissive model.
`qwen-image` and `qwen-360` are **two recipe ids over one base**, not one model with a flag: the
router keys on `(capability, model)` and nothing else (40 D1), so a client asking for `qwen-image`
must never receive a panorama, and a `loraScale` header would make what you get depend on a header —
the reproducibility problem 48 D6 already refused for quantization.

What the *worker* does about two recipes sharing a base is an optimisation and is **not part of the
contract**: `donor_for` finds a resident pipeline with the same `base_key` (repo, revision, variant,
dtype, quantization), `unload_lora_weights` + `load_lora_weights` swaps the adapter in seconds rather
than the 40–90 s a 20B reload costs, and **any failure falls through to a full load** having
discarded the pipeline whose adapter state is now unknown. Adapters are applied inside
`_from_pretrained` — the one place a pipeline is constructed (v3.14.1) — so the background prefetch
*proves* the LoRA loadable exactly as a request will load it, and a mismatched one is never declared
rather than failing on somebody's first request. The readiness marker carries an adapter fingerprint
for the same reason: trusting a marker written for different weights would serve the wrong model
under the right id.

**D2 — The trigger phrase is appended when missing, and the response says it happened.** Three
options, and two were rejected out loud. *Silently rewriting the prompt* — no: this repository's
most-repeated sentence is that nothing is silently substituted, and a prompt is the user's own words.
*Refusing a prompt without the trigger* — no: pedantry about a model whose entire purpose is one
thing, and it makes the first request everybody sends a `400`. So it is appended when absent, and
`prompt_augmented` plus the phrase travel in the response. `autoTrigger: false` turns it off and the
flag is reported **either way**, for a recipe that has a trigger — a client that had to infer
"nothing happened" from a missing key is a client guessing about its own prompt. A recipe with *no*
trigger reports neither, because a permanent `false` on every SDXL response is a field that means
nothing.

**The trigger is a recipe constant and therefore not content**, which is what makes it loggable and
is worth having: "why does this not look like a panorama" is almost always "the trigger did not
apply", and a diagnosis nobody can see is not one. The prompt it was appended to is still never
written anywhere — `ImagePrivacyTests` asserts the augmented form is absent from the logs too, since
a worker echoing the rewritten prompt back into a payload the hub logs would leak the original with
three words on the end of it.

**D3 — A 2:1 aspect is enforced, and the refusal names the reason rather than only the list.**
360° of longitude over 180° of latitude is exactly two to one. A wrong size on a flat recipe gives
you duplicated limbs — visibly bad. A non-2:1 equirectangular render gives you a picture that looks
perfectly fine and wraps wrongly, and the person who finds out is wearing a headset three days later.
*Recorded deviation:* the brief listed this under `ImageRenderer`, and the edge still cannot do it —
phase-46 D6's deviation is unchanged, a recipe is a file on the node and the hub has no catalogue.
The **worker** writes the sentence and `ImageRenderer` renders the 400 without reading it (29 D6).

**D4 — Projection is a declared property of a result, on every surface, including `flat`.**
`ImageProjections` in `InferHub.Shared`; the response body per image, the job document, and
`X-InferHub-Image-Projection` on the content route — which is the one request with no JSON to carry
it. **A flat recipe reports `flat` rather than omitting the field**, and that is a deliberate
exception to phase-28 D5's "absence is a fact": there, absence meant nothing had been *measured*;
here the field is a declaration, and an omitted one is indistinguishable from a node too old to have
an opinion. A client that has to tell those apart has learnt nothing. Nothing infers a projection
from an aspect ratio — a 2048×1024 photograph and a 2048×1024 panorama are the same pixels.

**D5 — The seam is measured and reported always, and repaired only on request** *(amended in phase
55 — the original clause read "never repaired", and the amendment is one word wide)*. Mean absolute
difference between the first and last columns — adjacent once wrapped — over 255. Two numpy
operations on an array the VAE already produced, which is why it is unconditional: a metric behind a
flag is a metric nobody has. Over `Tools:Image:SeamWarnThreshold` (0.08) the result carries a `seam`
warning, and it is a **warning on a 200**: phase-35 D4 against phase-37 D4 again, because a visible
seam is the operator's own aesthetic judgement and failing a two-minute job over a threshold would be
the tool overriding the person. **Nothing repairs unasked** — a repair run without being asked bills
somebody for a decision they never made, and **no threshold triggers one**, which is the half of this
decision phase 55 leaves exactly as it was. What phase 55 added is the asking; see its block below.
`seam_delta` returns `None` rather than raising on anything unexpected: a measurement that could fail
a two-minute job is worse than no measurement.

**The viewer is hand-written WebGL, and rule 3 is why.** `wwwroot/pano.js` — a sphere, a texture and
two matrices, no npm, no bundler. three.js from a CDN would also put a third-party script on an admin
console that holds cordon and model-pull rights, which is a worse trade than an afternoon of
`gl.texImage2D`. It picks its renderer from the **declared projection**, never from the aspect ratio,
and a browser with no WebGL gets the flat image and a sentence saying so rather than a black
rectangle (39 D6's instinct, in a canvas).

*Recorded deviations, on purpose:*
- **`ImageRenderer.Envelope` is now the one place the OpenAI Images envelope is written**, and it
  builds dictionaries rather than anonymous types. Three surfaces produced it by hand, and the
  global `WhenWritingNull` policy is how the hub came to emit `revised_prompt: null` while a solo
  node **omitted** it — for three releases, with a parity suite running. Which keys are *present* is
  part of this contract, so it is spelled rather than inherited from a serializer option.
- **`qwen-image` gained `guidanceParameter: "true_cfg_scale"`.** Qwen's MMDiT has two guidance
  inputs and this pipeline's real classifier-free guidance is the second one; passing the wrong one
  does not error, it produces a picture that is plausible and not what the recipe was tuned for.
  Upstream's own `run_qwen_image_nf4.py` uses `true_cfg_scale`, and phase 48's verification never
  generated a Qwen image at all, so no observed behaviour changed under it.
- **The LoRA's quantization variant does not have to match the base's.** Settled from upstream's
  reference script rather than assumed: it pairs an **nf4 base** with the **int8-trained** adapter,
  and the int4-trained ones exist for fp8 transformers, where downcasting artifacts are the problem.
  Written into the recipe's `notes` field, because "which loading path" is exactly the thing a later
  reader will otherwise re-derive wrongly.
- **The console panel holds its own client key**, like the documents panel: image jobs are guarded
  by `Auth:ApiKeys` and the admin key the rest of the console uses will not open one. There is no
  *list* of image jobs — the hub has no route for one, and inventing a client-scoped listing here
  would be phase 51's job done in the wrong phase.

**Rule 5 survived again.** **Zero** new `PackageReference`, no npm, no CDN script, no image library —
`InferHub.Shared.csproj` is still an empty `<Project Sdk="Microsoft.NET.Sdk">`, and the only thing
that ever decodes a pixel is the browser.

### Phase 50 (editing: img2img, inpainting, variations) — also load-bearing

**Bytes travel hub → node for the first time.** Phase 40 built the attachment path and phase 42 used
it in one direction only; an edit is the first thing in this project's history that sends a
multi-megabyte payload *down* the mesh connection. `ImageEditTests` pushes 3 MB across a real wire
and asserts **the node is still registered afterwards** — the v3.10.0 assertion, in the direction
nobody had tested.

**D1 — `image-edit` is its own capability kind, and the catalogue splits by a recipe field.**
A recipe declares `operations: ["generate"]` or `["generate", "edit", "variation"]`; the worker
declares `image` for the generators and `image-edit` for the rest. **Both frames are always sent,
empty ones included** — an empty list is a declaration that this node serves nothing under that kind,
and omitting the frame would leave a previous declaration standing on a node that can no longer
honour it. A second kind rather than a per-model operation list, because the router filters on
`(kind, model)` and nothing else (40 D1): teaching it to read a nested operation set means teaching
the affinity, the queue and the saturation logic the same thing. It is also a real distinction —
FLUX.1-schnell has no official inpainting pipeline and SDXL does.

**The 503 names the recipes that *can* edit**, and that is not the model catalogue phase-46 D6
refused: it is the fleet's own capability declarations, which the hub already holds. "No" with no
alternative sends somebody to the docs; "no, but these" is actionable.

`CapabilityKinds.IsImageKind` is what everything that reasons about a *recipe* asks — the licence
gate, the VRAM budget, the residency map. **Editing and generating are separate for routing and not
for any of those**, because an edit loads exactly the same weights (`from_pipe` reuses the
components). A node that applied its licence gate to `image` only would happily edit with a model
whose licence nobody accepted.

**D2 — OpenAI's mask convention is inverted from the library's, and the conversion happens in the
worker. This is the decision the phase turns on.** OpenAI's edits API treats a **fully transparent**
pixel as the area to edit; `diffusers` takes a mask where **white** is the area to inpaint. Getting
it backwards does not error — it edits everything *except* what the caller selected, which reads as
a broken model.

> **Recorded deviation from the phase brief.** The brief put a `MaskConverter` in `InferHub.Shared`.
> It cannot live there: converting one convention to the other means reading an alpha channel out of
> a PNG and writing a greyscale one back, and **nothing in this codebase's C# ever decodes a pixel**
> (phase-46 D6) — there is no image library on the hub, by design and by invariant, and hand-rolling
> a PNG decoder to avoid taking one would be the same mistake with more code. So
> [MaskConventions](src/InferHub.Shared/Images/MaskConvention.cs) decides what the two conventions
> **are** and what a caller may say; the inversion happens where PIL already is. It is named
> `MaskConventions` rather than `MaskConverter` because a converter that converts nothing is a lie in
> a name — the same correction phase 46 made to `Metrics.RecordAudioUnits`.

The consequence is the one phase-46 D6 and phase-49 D3 already accepted twice: **a mask with no alpha
channel costs one round trip to find out**, because the edge cannot open it. The worker answers
`invalid_request` and `ImageRenderer` renders the 400 without reading the message (phase-29 D6).
Under OpenAI's convention a fully opaque "mask" selects **nothing**, which no caller has ever
intended — reading it as "edit everything" would be a silent substitution of the most destructive
possible interpretation, and reading it as "edit nothing" would return the input with a 200 on it.
`X-InferHub-Mask-Convention: openai | luminance` lets a caller who already has a white-is-edit mask
say so; an unknown value is a `400` that names both **and says which is which**, because two words
whose difference is invisible until you look at the picture are not a helpful list.

**A mask is never rescaled.** A mask names *which pixels*, so a mask whose size differs from the
image's is a `400` naming both sizes rather than a resize — scaling somebody's selection lands the
edit next to what they chose, which looks like a bad model rather than a bad mask.

**D3 — `strength` is a header, and what is metered is the steps it actually ran.** OpenAI's edits API
has no `strength` and image-to-image without one is meaningless, so `X-InferHub-Image-Strength`
(0–1), phase-46 D1's shape. Absent, the **recipe's** `defaults.strength` applies — the edge has none
to invent and deliberately omits the field rather than guessing, because a number chosen at the edge
would be the edge deciding how far an edit moves away from somebody's photograph.

`diffusers` enters the schedule at `int(steps × strength)`, so 30 steps at 0.6 denoises for 18 — and
**18 is what the worker reports, what the progress frames count to, and what the ledger gets**.
Metering the asked-for 30 would bill for work nobody did, which is phase-42 D7's "the unit the work
is in" applied to a knob rather than to a modality.

**D4 — Input attachments ride the existing path and are capped in both grains.** Each part is bounded
by `Tools:MaxAttachmentBytes` (what the *node* enforces, so a request that passed the edge and failed
at the node is impossible) and the picture and mask **together** by `Images:MaxRequestBytes` — a
separate key because the two directions are separate risks with separate arithmetic: outbound is `n`
renders of a declared size, inbound is one upload somebody else chose the size of. Both refusals are
`413`s naming their key, at the edge, before anything is buffered onward.

**The caller's filename is dropped and the parts travel as `image` and `mask`.** What somebody called
a file on their disk is metadata about their day (phase-42 D5); what the worker needs is the *role*.

**A variation takes no prompt, and a prompt on one is a `400` naming the other route.** OpenAI's
variations API has no prompt field, and `/v1/images/edits` *without* a mask is already "img2img with
a prompt" — so accepting one here would be a second dialect for a convenience that exists. Ignoring
it would be worse: a caller whose prompt vanished silently would conclude the model ignores prompts.
A mask on a variation is refused for the same reason.

**`POST /api/images/jobs` takes JSON or multipart, and that is not phase-47 D1's refused flag.** D1
refused `background: true` because it made one route answer two incompatible *response* shapes; here
the response is the same job document either way and the request shape is decided by `Content-Type`,
which is what content types are for. **A multipart submission must name its `operation`** — defaulting
it would let a typo turn a variation into an edit, and this is InferHub's own contract where ceremony
is cheaper than a silent substitution.

*Recorded deviations, on purpose:*
- **`ImageRenderer.Generation` became `ImageRenderer.Render`**, and `ImageJobRegistry` /
  `LocalImageJobRunner` now hold an `IImageRequest` rather than an `ImageGenerationRequest`. Phase
  47's queue, progress, cancel, retention and metering are identical for an edit, and a second job
  path would be two ideas of fairness on one GPU — the thing phase-47 D1 built the shared path to
  prevent. `busyNodes` is deliberately **not** split by capability either: the resource a node has
  exactly one of is the card.
- **The edge does not check that a recipe supports the operation**, only that the fleet declares the
  capability. The worker refuses by name for a solo caller who reaches it directly. Phase-46 D6's
  deviation, unchanged: a recipe is a file on the node.
- **The multipart reading is hand-copied per host** (`ImageEndpointSupport.ReadEditAsync` and
  `LocalImageForm`). Phase-37 D6's line: the ten lines that touch `IFormCollection` are plumbing,
  and every *sentence* comes from `InferHub.Shared`. `ImageParityTests` grew five arms, including
  the mask refusals, because that copy is the parity risk.
- **The echo worker reads the input files for real** and checks the mask's alpha channel and its
  dimensions out of a genuine IHDR. A test fixture may decode a PNG; the hub may not. A stub that
  agreed with itself would prove nothing about the one thing this phase adds.

**Rule 5 survived again.** **Zero** new `PackageReference`, no image library anywhere in C#, and
`InferHub.Shared.csproj` is still an empty `<Project Sdk="Microsoft.NET.Sdk">`.

### Phase 55 (the seam can be repaired, because somebody asked) — also load-bearing

**D1 — Repair is asked for per request, and the default answer is still no.** `Tools:Image:SeamRepair`
(`off` default, then `blend`, `diffuse`, `any`) is what an *operator* permits;
`X-InferHub-Image-Seam-Repair` chooses within it. Two gates in phase-41 D2's shape, and the ceiling
is the node's — in solo mode that node is also the edge, and the answer is the same one.
**Considered and rejected: a recipe field that repairs every panorama from that recipe.** It reads as
a property of the model and is in fact a property of somebody's budget: the same recipe serving a
preview grid and a hero shot wants different answers, and a recipe cannot tell them apart. **A
threshold that triggers a repair was rejected in the same breath** — that is 49 D5 with the consent
removed and a helpful expression on.

**`diffuse` does not imply `blend`.** The four values name mechanisms rather than tiers, so an
operator who thinks a feathered band is worse than an honest seam can permit only the real repair;
`any` is how "both" is said. `SeamRepairModes.Permits` is the one place that decides it.

**D2 — The default mechanism is not a generation pass at all.** `blend` halves the jump between the
two columns the metric compares and ramps each half back to zero over ~2% of the width, so the
extreme columns meet exactly in the middle: numpy, milliseconds, no VRAM, **no steps and nothing
added to the ledger**. `diffuse` is upstream's roll-and-inpaint and is the expensive, better one.
**Considered and rejected: shipping only `diffuse`** — it makes the answer to "my panorama has a line
in it" cost a second render every time, which is the bill 49 D5 refused to hand anybody.

**The trade `blend` makes is stated rather than hidden, and the honest statement is narrower than
the brief's.** It closes a **tonal** discontinuity, not a **structural** one: because the feather is
exact at the join, the number essentially always falls, and a seam cutting through a doorway comes
back with no visible step in brightness and the doorway still not lining up. Saying "it softens the
seam" would be describing a cross-fade — which was the other implementation, and it ghosts.

**D3 — `diffuse` was established against the pinned library before it shipped, and it is a refusal
that names the reason if it ever cannot run.** `diffusers==0.36.0`'s
`AUTO_INPAINT_PIPELINES_MAPPING` maps `qwenimage` → `QwenImageInpaintPipeline`, whose constructor
takes the *same five components* `QwenImagePipeline` does — so `AutoPipelineForInpainting.from_pipe`
re-derives it over the resident weights at no VRAM cost, LoRA included, exactly as phase-50 D1's
`derived_pipeline` already does for an edit. That path is reused rather than rebuilt, and its
existing failure is exactly D3's requirement: a pipeline family diffusers cannot re-derive fails
**naming the class**, and `diffuse` is never quietly served as `blend`.

> **What was *not* established: any of this on a GPU.** The mapping and the constructors were read
> out of the pinned wheel; no panorama has been rendered, no repair has been looked at, and no
> before/after pair has been measured on real weights. The brief asked for a GPU box and there was
> none. See the release notes, which say the same thing where somebody looking for a number will
> find it.

**D4 — A repair that does not improve the number is reported and discarded.** Measure, repair,
measure again, keep the original if the delta did not fall — and report `seam_repair`, both numbers,
and the `seam` warning the image still earns. **`seam_delta` is always the current image's**, so a
client that never heard of this phase reads the field it already knew and gets a true answer about
the bytes it holds; `seam_delta_before` is what the same measurement said first. **Two equal numbers
are a real outcome**, not a bug: the pass ran and did not help. A repair that quietly made a seam
worse is the one outcome nobody would ever go looking for.

**D5 — `blend` adds nothing to the ledger and `diffuse` adds its real steps, in the existing unit.**
`megapixel_steps` already means what a pass costs, so a `diffuse` repair is `int(steps × 0.4)` more
of them rather than a unit of its own — one number an operator has to understand. **A discarded
repair is still metered**: the GPU did the work, and a bill that depends on whether the outcome was
good is a bill nobody can predict. `blend` runs no steps and is metered as none, because inventing a
charge for two numpy calls would make the cheapest path look like a decision.

**D6 — The repair's steps are in the progress total from the first frame.** `total_steps` includes
them before step one goes out. **Considered and rejected: emitting the repair as a second progress
run** — a bar that reaches 100% and then starts again is a bar that has lied once.

*Recorded deviations, on purpose:*
- **The operator's ceiling is enforced in the worker, not in a node-side clamp**, which is where the
  brief's task list put it. Nothing on the node parses an image payload — `ImageRecipeCatalogue`
  reads three fields out of *recipe files* and the runtime has never seen a request body — so a
  clamp there would mean teaching the node to read diffusion requests to enforce a key the process
  that spends the steps can enforce itself. This is 48 D5's shape with the redundant half removed:
  the node **states** the ceiling into the child's environment (41 D3 clears it first), and the
  worker refuses **naming the key**. `ToolOptions` holds the key and its validator; `SeamRepairModes`
  holds what the words mean.
- **The header is parsed for edits as well as generations.** `run_batch` is literally the same loop
  for both, so honouring it on one route and dropping it on the other would be a difference nobody
  could explain. Today's catalogue has no equirectangular editor, so what it buys is that the day one
  lands, nothing has to be remembered.
- **The content route's three seam headers are emitted only when a repair was asked for.** Gating
  them is what lets "a request with no header is answered exactly as v3.22 answered it" cover the
  header list too, which is the only version of that claim worth making.
- **The echo worker implements the same `blend`, and a deliberately bad repair behind
  `--image-repair-worse`.** D4's discard has no natural failing case for `blend` — the feather
  matches the extreme columns by construction — and the mechanism that genuinely can fail needs a
  card. Rather than leave the rule untested, the fixture provides a mechanism that fails and the
  assertion is on the *rule*.

**Rule 5 survived again.** **Zero** new `PackageReference` — `numpy` was already in
`requirements-diffusion.txt` — and `InferHub.Shared.csproj` is still an empty
`<Project Sdk="Microsoft.NET.Sdk">`.

### Phase 57 (video: one model, and four facts that were read rather than guessed) — also load-bearing

**The same worker, the same loader, the same gates.** A recipe says `"media": "video"` — **absent
means `image`**, which is why the seven recipes that predate this phase changed by zero bytes
(40 D1's "null is today's behaviour", third use) — and `capability_frames` declares it under a third
kind. **Considered and rejected: `video_worker.py`.** A second worker is a second copy of the
readiness marker, the eviction, the licence gate, the VRAM budget and the `local_files_only`
prefetch, every one of which is about *weights on a card* and none of which is about what comes out
of the pipeline; it would also put two multi-gigabyte processes on one GPU the first time somebody
enabled both.

**D1 — Four facts about `Wan-AI/Wan2.1-T2V-1.3B-Diffusers` were established from the pinned wheel and
the repo's own configs, and each one produces a plausible non-failure when it is wrong.**

1. **The VAE loads separately, in `float32`, under a `bfloat16` transformer.** Upstream's example
   does exactly that; a uniform bf16 load does not error, it is the difference between a video and
   noise, discovered four minutes into a job. `vaeClass` **names** the class rather than inferring
   it — inferring which VAE a repo wants is 29 D5's capability registry by the back door.
2. **`flow_shift` is a scheduler setting, not a call argument, and this repo already sets it.**
   Passing it to `__call__` is a `TypeError`. Upstream's example sets 5.0 by hand because it is
   written for the **14B 720p** model; the 1.3B repo ships `flow_shift: 3.0` — the 480p value — in
   `scheduler/scheduler_config.json`. So `schedulerFlowShift` matches what is checked in, and the
   override exists for the 720p entry phase 58 will add.
3. **Height and width divide by 16, and frames sit on a 4k+1 grid.** `check_inputs` and
   `prepare_latents` respectively. Both are recipe data, so 58 inherits them rather than re-deriving.
4. **"1.3B" names the transformer only.** The text encoder is UMT5-XXL at ~11B, every weight in the
   repo is fp32 with **no fp16 variant**, and the download is **~29 GB**. That is v3.14.1's
   `variant`-is-not-`dtype` lesson in the one shape where there is nothing to fix — there is no
   variant to ask for — so `vramMiB` (15 500) is sized from the encoder and the disk cost is
   documented rather than discovered.

**D2 — A node that cannot encode does not declare `video` at all.** `diffusers.utils.export_to_video`
**warns and silently drops to an OpenCV `mp4v` writer** when `imageio` is absent: a container nobody
chose, from a code path nobody read, on a job that already cost minutes of card. So `can_encode_video`
is asked once per declaration (46 D7's withdraw-before-the-first-failure), `imageio` +
`imageio-ffmpeg` are pinned, and `Dockerfile.diffusion` **asserts the import at build time** —
46 D9's `docker build` step rather than a thing to remember. `imageio-ffmpeg` vendors a **static
ffmpeg binary in the wheel**, so "which encoder was in 3.25.0" has a version for an answer rather
than whatever the distribution mirror held that week (39 D9).

**D3 — `generate_video` is not `run_batch`, deliberately.** That loop is per-image and every argument
it takes — `n`, the per-image seed derivation, the seam measurement, the projection — is about a
still. Sharing it would mean six `if video` branches inside the function that is hardest to read, to
save a loop that runs once. **`fps` is not a caller's knob** (57's non-goals): re-timing the frames
at encode changes how fast the world moves in the clip, and the only honest setting is the trained
one until somebody measures the others.

**The refusals are the worker's, and they name the list.** A size outside `sizes` and a duration
outside `durations` are both `invalid_request` — 46 D6's deviation unchanged, because a recipe is a
file on the node and the hub has no catalogue. The duration refusal says *why* it is a refusal rather
than a rounding: "a frame count is fixed by the model's latent grid".

**Rule 5 survived again**, and rule 7 met its fourth kind of content: the prompt is not logged, and
**no intermediate frame is ever decoded or written** — the temptation is stronger here than anywhere,
because a first frame would make a lovely progress thumbnail and it is a picture of what somebody
asked for.

### Phase 58 (the video catalogue: a second model, a third, and a ceiling that refuses one)

> **Moved here in this phase, from 48 D6 in `src/InferHub.Node/CLAUDE.md` (52 D2).**
> **Quantization is a recipe field with three values and a stated cost:** `none | int8 | nf4` through
> `diffusers`' native `bitsandbytes` integration, applied to the components `quantizeComponents`
> names — which for Qwen-Image **has to include the text encoder**, because 8.3B left at bf16 is the
> difference between fitting a 24 GB card and not, and which for `wan-t2v-14b-720p` includes it for
> the same reason one model larger. **It is a recipe field rather than a request parameter because it
> changes what the model *is*:** two requests to `qwen-image` that quantized differently produce
> different images from the same seed, and a per-request knob would make reproducibility a function
> of a header nobody logged. An operator who wants both ships two ids. `vramMiB` is the **quantized**
> figure the node's gate admits against and `vramUnquantizedMiB` is documentation, because
> "Qwen-Image needs 19 GB" and "Qwen-Image needs 60 GB" are both true sentences about different
> recipes. **One mechanism** — GGUF, Nunchaku and TensorRT are each faster on some model on some card
> and each is a second thing to reason about when a picture comes out worse than expected.
>
> **`bitsandbytes` arrived with its first consumer**, which is why phase 46 refused to carry it: a
> pinned dependency nothing imports is a pin nobody can tell is wrong until the release that needs
> it. It is a line in `requirements-diffusion.txt`, in phase-39's `curl` category, and no
> `PackageReference` (rule 5).

**A catalogue of one proves nothing about its own fields.** 57 shipped every field video needed and
exactly one recipe using them, so `fps` fell back to 16 because the only recipe *was* 16, and
`schedulerFlowShift`'s override had never overridden anything. `wan-t2v-14b-720p` and `cogvideox-2b`
are what make each of them able to be wrong.

**D1 — `fps` is required and the 16 it fell back to is deleted.** A default here is a guess about
somebody else's model: CogVideoX-2b is **8**, and encoding its 49 frames at 16 does not error — the
clip plays at double speed and the model reads as bad at motion. That is 57 D4's *plausible
non-failure* reintroduced by a convenience. `load_recipes` now refuses to offer a video recipe with
no `fps`, none with an empty `durations` list, and none whose `defaults.seconds` is outside that list
— the last of which would refuse every request from the caller who named no duration, which is the
caller trusting the recipe. All three are 41 D6's withdraw-*before*-the-first-failure, and each names
the field to add. **Considered and rejected: validating on first use** — the first use is inside
somebody's job, minutes in.

**D2 — The 14B repository ships `flow_shift: 3.0` too, so the override is load-bearing rather than
defensive.** 57 D4 built `schedulerFlowShift` for "the 720p entry phase 58 will add, where 5.0 is
wanted and the repo may not say so". It was read rather than assumed:
`Wan2.1-T2V-14B-Diffusers/scheduler/scheduler_config.json` is byte-identical to the 1.3B's on that
field, and 3.0 is the **480p** value, while upstream's own 720p example passes 5.0 by hand. Without
the override a 720p render gets the wrong sigma schedule, which does not error and does not obviously
look wrong.

**D3 — `vaeTiling`, because a video job's peak allocation is at decode and it lands after all the
expensive minutes.** The loop holds a latent; the VAE then materialises every frame at full
resolution at once. `AutoencoderKLWan` and `AutoencoderKLCogVideoX` both expose `enable_tiling` in
the pinned wheel, and CogVideoX's example pairs it with `enable_slicing`, so `enable_vae_tiling` asks
for both and skips whichever the class lacks. **Considered and rejected: always tiling** — it trades
tile seams for headroom, which is the second kind of seam this project would then own, and 49 D5's
lesson is that a trade like that belongs to whoever asked for it. A failure to enable it is logged
and not fatal: losing a load over an optimisation is worse than the OOM it avoids being possible.

**D4 — `cogvideox-2b` offers one size and one duration, and that is the model rather than a
default.** `transformer/config.json` has `use_rotary_positional_embeddings: false` with
`sample_height: 60`, `sample_width: 90`, `sample_frames: 49` — learned positional embeddings sized
for exactly one grid — and the model card says *"720 x 480, no support for other resolutions
(including fine-tuning)"*. 49 frames at 8 fps is **6.125 s**, so the offer is labelled `6` and the
response reports 6.125 (57 D5, and the gap is wider here than Wan's hundredth of a second, which is
the point). The refusal a caller meets reads *"it offers: 6"* — a one-entry list is a catalogue, and
a range would be a lie.

**What was not established: anything on a GPU.** No clip has been rendered from either recipe, no
weight has been downloaded, and both `vramMiB` figures are arithmetic over the repositories' own file
sizes plus an activation allowance nobody has measured. Every other claim here is read from the
pinned wheel or from the models' checked-in configs. See the release notes, where somebody looking
for a number will find the same sentence.

### Phase 60 (the verification day) — three things the worker was wrong about, all found by running it

Recorded here rather than in `src/InferHub.Node/CLAUDE.md` because all three are about the
**worker** — the node's half is one environment variable — and because that file is at its budget.

**D1 — `offered()` has a third gate: the VRAM budget, which reaches the worker as
`INFERHUB_IMAGE_VRAM_BUDGET_MIB`.** The node has refused an oversized recipe by name since 48, and
the worker **fetched its weights anyway**, because `offered()` gated on licence and `cpuViable` only.
On a 24 GB box the default catalogue therefore queued ~75 GB for `wan-t2v-14b-720p` — a recipe the
node had announced at startup it would never offer. Not a routing hole (the hub is never told) and
not a licence hole: a disk-and-bandwidth one, invisible until a volume filled. This is 48 D5's shape
for the other gate — *the node decides what it declares, the worker is the lock on the process that
would actually spend the resource* — and the fetch planner is the third place that spends one.
**Absent, not zero, when nothing was declared** (28 D5): a worker reading `0` cannot tell "no card"
from "nobody said", and one of those answers refuses the whole catalogue.

**D2 — `diffusers` uses `ftfy` and `peft` without declaring either, and both fail at *request* time.**
`WanPipeline.prompt_clean` calls `ftfy.fix_text` unconditionally under an
`if is_ftfy_available(): import ftfy`, so **every** video request died with
`NameError: name 'ftfy' is not defined` *after* the weights had loaded — minutes of card, spent, for
a library nobody asked for. `load_lora_weights` **is** the PEFT backend, so `qwen-360` raised
`ValueError: PEFT backend is required for this method` during the background prove and simply never
became offerable; the node said nothing louder than "fetching". Both are now pinned in
`requirements-diffusion.txt` and **asserted at build time** beside torch and the encoder, which is
the only thing that stops the v3.10.0 shape recurring. Three releases shipped without them because
nothing had ever run a video request or a LoRA recipe against a published image.

**D3 — A manifest that does not name a kind throws that kind away, so `diffusion.json` names
`video`.** `ToolWorkerPool.Narrow` iterates the **manifest's** capabilities and drops anything a
worker reports outside them — the manifest is the operator's ceiling (41 D2), which is right. Phase
57 added the `video` kind, 58 catalogued three video recipes, 59 built a console for them, and the
manifest was never told: the worker declared `video: wan-t2v-1.3b`, the node discarded it, and **no
clip could be generated through any published image**. `BundledNodeTests` now keys on the shipped
recipes' `media` rather than on a list in the test, so a fourth modality fails on the day its first
recipe lands.

### Phase 70 (piper streams) — one chunk per sentence, split so it fits

`PiperVoice.synthesize()` yields **one `AudioChunk` per sentence** and `synthesize_wav` is nothing
more than that loop writing into a `wave` file — so the streaming path is the same synthesis with a
different sink, not a second engine. Read out of the library rather than the docs, which is the
phase-57 habit.

Two things are deliberate and both are about somebody else's constraints:

- **The samples go out headerless whatever the caller asked for.** The 44-byte wav header is the
  edge's, written once from the rate on the first chunk (70 D4), because only the edge knows whether
  `wav` or `pcm` was asked for and only the first chunk knows the rate. A worker that wrote its own
  header would produce one per chunk.
- **The split is `_CHUNK_BYTES` (16 KiB of PCM), not the sentence.** "One sentence" is not a size: a
  caller may send four hundred words with no full stop in them, and a frame over the node's
  `ToolProtocol.MaxChunkPayloadBytes` fails the job (70 D2). 16 KiB is ~21.8 KB once base64 and the
  envelope are on it — under SignalR's own 32 KB default — and ~0.37 s of audio at 22.05 kHz, which
  is the latency granularity a caller actually feels.

Every frame carries `sampleRate`, `sampleWidth` and `channels`, not only the first, so the edge can
refuse a worker that changes its mind halfway instead of concatenating two rates. A format that
cannot be streamed is refused here as well as at the edge — `/api/tools/speak` forwards a payload
verbatim, and a worker that only works when somebody else validated for it has a hole in it.

### Phase 80 (rerank_worker.py: a cross-encoder tool worker, the shape whisper/piper already proved)

**A JSON-in/JSON-out worker with no file at all.** Every worker before this one carries at least one
attachment (audio in, audio out, an image). `rerank_worker.py`'s request is
`{"query": "...", "documents": ["...", ...]}` and its answer is `{"scores": [...]}` — both plain
`request.payload`, nothing in `request.files`. This is *why* the .NET side needed no new HTTP route
(D1 in `plan/phase-80-cross-encoder-reranker.md`): `/api/tools/{capability}` (phase 41) was already
JSON-shaped for exactly this case, and the dialect-specific routes audio needed (phase 42) exist for
multipart-in/binary-out, neither of which applies here.

**`sentence_transformers.CrossEncoder` is one library across four model names**, the same shape
`faster-whisper` gives `whisper_worker.py` across its six sizes: `model.predict([[query, doc], ...])`
returns one float per pair in the order sent, so there is no score-to-document alignment to get
wrong on the Python side — the worker returns the list in the same order `documents` arrived in and
the .NET side (`RerankPrompt.Apply`) does the sorting.

**`cached()` cannot reuse `whisper_worker.py`'s `_MODELS`-lookup trick.** Faster-whisper ships its own
name → repo map to check against; sentence-transformers has no such registry to ask, so `cached()`
here walks `HF_HOME` for `models--{org}--{name}` directly — the same convention every
`huggingface_hub` cache uses, just without a library-provided table to consult first. If a future
`sentence-transformers` release changes that cache-directory convention, this is the one function to
revisit; `whisper_worker.py`'s equivalent would not need the same fix.

**D5 — `CrossEncoder` is imported at module scope, on the main thread, not lazily inside `load()` the
way `faster-whisper` is in `whisper_worker.py`. Found by running the worker, not by reading it.**
Driven directly through the real process protocol (`hello`/`ready`/`request`/`result`), the first
version — lazy import inside `load()`, called on the per-request thread `Worker._handle` spawns for
every job (v3.16.2's one-reader shape) — deadlocked hard on the first request, every time.
`faulthandler.dump_traceback(all_threads=True)` pinned it exactly: stuck inside CPython's import
machinery loading numpy's compiled `multiarray` extension. The identical import from a plain
background thread with nothing else happening completes in a few seconds; a main thread parked in a
blocking `stdin` read *plus* a second thread loading a large native extension for the first time is
what triggers it — a loader-lock class of hazard, not a bug in the scoring logic, and not one
Whisper/Piper have ever hit because the `:tools` image is Linux-only (this is very likely
Windows-specific — native `.pyd` loading has different lock semantics than Linux `.so` loading —
**unconfirmed on Linux itself**, since no Linux box was available to cross-check this session).
Moving the import to module scope pays the cost once at boot, before `Worker.run()` ever spawns a
request thread, which sidesteps the whole hazard class rather than working around one instance of
it — and means `ready` genuinely means ready rather than "ready, plus a surprise multi-second import
for whoever's first request." **Whisper/Piper's own lazy-import shape is left exactly as it is**:
changing a working pattern to guard against an unconfirmed-on-Linux hazard would be fixing something
that has never actually failed, on the strength of a Windows-only repro. **It failed in 163, and 164 D1 fixed the cause in the library** (below).

After the fix, verified for real: a leave-policy passage scored `7.46` against "how much annual
leave," an unrelated one `-11.23` — correct ranking; a bad-model request refused `invalid_request`,
matching what `CrossEncoderReranker`'s .NET-side fallback expects; a second call for an
already-loaded model answered in `26 ms` (cache hit, `local_files_only` behaving as every other
`from_pretrained`-based loader in this ecosystem does).

Rule 5 holds the same way it does for every prior tool: `sentence-transformers` is a line in
`requirements-tools.txt`, not a `PackageReference`, and `InferHub.Shared.csproj` is untouched. It is,
however, the dependency that pulls `torch` into the `:tools` image for the first time — flagged in
the requirements file itself and worth restating here, since every dependency before it in that file
was deliberately torch-free.

### Phase 84 (bg_tts_worker.py: a second `speak` engine, and three bugs found by running it)

**A `speak` capability was already served by Piper. This is not a Piper voice.**
[`beleata74/bg-tts-v5`](https://huggingface.co/beleata74/bg-tts-v5) (MIT) is a 250.8M-parameter
encoder-decoder Transformer over NVIDIA's NanoCodec, trained on ~700 hours of Bulgarian speech —
nothing `onnxruntime` can load, and nothing Piper's per-voice `.onnx`/`.onnx.json` pair shape fits.
It needs `torch` plus `nemo_toolkit[asr]` (for the codec only — nothing here touches ASR) and a GPU
to run at a usable speed, so it ships as a sixth image, `:tts-bg`, for the exact reason `:diffusion`
is a fifth rather than a flag on `:tools`: stacking NeMo's dependency tree (pytorch-lightning, hydra,
omegaconf, on top of its own pinned torch) onto `:diffusion` would put two pinned CUDA builds next to
each other, the "two engines, whose pin wins" question phase-39 D9 exists to avoid asking.

**D1 — Two model names, one loaded checkpoint.** The checkpoint bakes in `speaker_id` 0
(AI-generated, clear, fast) and 1 (a real voice, tuned for 250-320 character passages) rather than
shipping as separate weight files, so `bg-tts-v5-spk0` and `bg-tts-v5-spk1` are declared as two
models sharing one loaded model/tokenizer/codec. A caller who asked for one speaker and got the
other has the same wrong-voice problem Piper's own README already warns about (70's header), and the
model name is what pins it — no `voice` field that could silently pick a different speaker than the
one requested.

**D2 — No streaming, no `speed`, both refused by name.** The model has no chunked/incremental decode
path to hang a `stream` frame off (unlike Piper's per-sentence `synthesize()`) and no length-scale
knob to honour an OpenAI-style `speed`. Silently ignoring either would be the substitution this
repository's most-repeated rule refuses; both come back `invalid_request` / `unsupported_format`
naming the reason.

**D3 — Two real bugs in the vendored inference code, found by running it against the real 2.9 GB
checkpoint, not by reading it.** `tts_v5/` (vendored into `bg_tts_v5/`, not a PyPI dependency — see
`bg_tts_v5/NOTICE.md`) is upstream's own source, and upstream's own example script never actually ran
end to end against `torchaudio==2.6.0`'s `soundfile` backend:

1. `codec.py`'s `tokens_to_wav` did `torchaudio.save(output, wav.squeeze(0), ...)`. `decode()`
   returns `[batch=1, samples]` — already the `[channels, samples]` shape torchaudio wants — so
   squeezing the only leading dim of size 1 collapsed it to a bare 1D tensor and every single
   synthesis failed with `ValueError: Expected 2D Tensor, got 1D.` Fixed by only squeezing when the
   result would still be at least 2D.
2. The same call wrote IEEE-float WAV (`wFormatTag == 3`) by omitting `encoding`. Every other
   InferHub `speak` worker — this one included — derives `pcm` from a saved `wav` through Python's
   own `wave` module, which refuses float WAV outright (`wave.Error: unknown format: 3`). Pinned to
   `encoding="PCM_S", bits_per_sample=16`, which is also what Piper's `wave.open(..., "wb")` already
   produces, so a caller comparing the two workers' `wav` output gets the same container either way.

Both are recorded as deviations in `codec.py` itself, at the lines they change, rather than only
here — the same place phase-49's `guidanceParameter` and phase-50's `MaskConventions` deviations
live, because the next reader of *that file* is the one who needs the reason, not only the next
reader of this one.

**D4 — The phase-80 D5 loader-lock hazard, one dependency heavier, found the same way: by driving
the worker through the real process protocol, not by reading it.** The first version imported
`torch` and `bg_tts_v5.codec` lazily inside `load()`, Piper's own shape. Driven with real `hello`/
`request` frames over real pipes, it hung forever on the very first request, every time, on Windows.
`rerank_worker.py`'s fix — move the heavy import to module scope, on the main thread, before
`Worker.run()` ever spawns a request thread — was necessary but **not sufficient** here: `bg_tts_v5.
codec.CodecV5._load_model` does its own lazy `from nemo.collections.tts.models import
AudioCodecModel` inside a method that only ever runs from `load()`, so importing the outer
`bg_tts_v5.codec` *module* at boot left that inner import still on the request thread, and the hang
persisted. `import nemo.collections.tts.models` had to be forced at module scope in
`bg_tts_worker.py` itself, ahead of `CodecV5`'s own import, before `ready` stopped lying about being
ready. Not confirmed as Windows-specific here the way phase-80 D5's was (no Linux box was available
to cross-check this worker either) — the fix costs nothing on Linux and everything on Windows, so it
stays regardless. The cause is 164 D1, fixed in the library.

**D5 — NeMo's own logger binds a `StreamHandler` directly to the `sys.stdout` object at import
time, and `contextlib.redirect_stdout` does nothing to it.** Found immediately after D4 stopped the
hang: the very first `AudioCodecModel.from_pretrained()` call wrote a bare
`[NeMo I ...] Model AudioCodecModel was successfully restored ...` line onto the worker's real
stdout — not JSON, landing mid-protocol, exactly the corruption `inferhub_worker`'s rule 1 warns
about, because `redirect_stdout` reassigns what the *name* `sys.stdout` points at and a handler that
already captured the concrete stream object at setup time never notices. `nemo.utils.logging`
exposes `patch_stdout_handler` as a context manager for exactly this, but it only holds for its own
scope; `_handlers["stream_stdout"].stream = sys.stderr` is set once, permanently, at module import,
which is what a background worker that logs for its whole lifetime needs rather than a context
manager re-entered per call.

**Verified for real, on an RTX 3090 Ti, the same bar phase 80 set: after D3-D5 landed, both speakers
synthesized real Bulgarian audio through the actual `hello`/`ready`/`request`/`result` protocol —
`bg-tts-v5-spk0` returned a valid 16-bit PCM `result` frame with real signal (not silence), matching
the two hand-run syntheses that first surfaced the D3 bugs. What was *not* established: Linux
behaviour for D4/D5 (this session had no Linux box, phase-58's caveat repeated), CPU-path timing (the
`device()` fallback is untested, only read), and the encoded formats (`mp3`/`opus`/`flac` share
`piper_worker.py`'s `ffmpeg` subprocess shape verbatim and were not separately re-verified here).

### Phase 88 (a panorama can come back as a cubemap, because somebody asked)

**D1 — `X-InferHub-Image-Reproject: cubemap` asks for it, and absent or `off` is v3.52 byte for
byte.** 55 D1's shape without the ceiling: the edge refuses an unknown value, neither absent nor
`off` puts `reproject` in the payload, and `resolve_reproject` refuses a flat recipe **before a step
runs** ("cannot be cut into a cubemap"). Parsed on the edit route too, for 55's recorded reason:
`run_batch` is the same loop. **No operator key.** `Tools:Image:SeamRepair` exists because `diffuse`
spends steps that land on a bill. This spends about a second of CPU, and a ceiling that guards
nothing is only a key somebody has to learn. *Rejected:* `response_format: "cubemap"`. That is
OpenAI's field, it means `b64_json` vs `url`, and a typed SDK refuses the value.

**D2 — One PNG, a horizontal strip, faces `px nx py ny pz nz` (`CUBEMAP_FACES`), each `width / 4`.**
The order is `GL_TEXTURE_CUBE_MAP_POSITIVE_X + 0..5`, the order three.js, Babylon, KTX and DDS
share. `cubemap_directions` is **the OpenGL table inverted** (GL 4.6 §8.13, table 8.19): each face's
`(sc, tc)` becomes a direction, with the PNG's first row as `t = 0`. The longitude origin is
three.js' `equirectUv` (`u = atan2(z, x) / 2π + 0.5`), so the panorama's centre faces +X and its
join sits on −X's centre column. `width / 4` keeps the equator's angular resolution. **Considered
and rejected:** six attachments per image. `n=4` would return 24 files, and every surface that
pairs attachment `i` with image `i` would need a second meaning for an index. The cross and grid
layouts were rejected too, because one named layout is a contract and a layout parameter is a test
matrix across every viewer.

**D3 — `width`/`height` stay the render's, and `projection: "cubemap"` says the bytes are a strip.**
`ImageRenderer.Units` meters `size × steps`, and the steps ran on the render. Reporting the strip's
geometry would bill a 2048×1024 render 25% less because of a header that changed nothing on the
card. `ImageProjections.Normalise` already keeps an unrecognised value (49 D4), so `cubemap` reaches
the response, the job document and `X-InferHub-Image-Projection` **with no C# change beyond the
constant**. *Rejected:* a `delivered_size` field. That is four record members to carry a number
`projection` already fixes (`6·w/4 × w/4`).

**D4 — The seam first, then the cube.** Render, measure, repair if asked, then cut. `seam_delta` and
`seam_repair` describe the panorama the faces were cut from, and `blend` + `cubemap` is the useful
pair. *Rejected:* measuring on the cube. It has twelve edges and no join, and an old field name
would carry a new meaning.

**D5 — A cut that fails keeps the panorama, declares it `equirectangular`, and warns `reproject`.**
`equirect_to_cubemap` returns `None` rather than raising, as `seam_delta` does. The per-image
projection is always the truth about the bytes, and `batch_projection` claims `cubemap` at request
level only when every image is one. *Rejected:* failing the job, which would throw away two minutes
of GPU over a numpy error on the last line (49 D5).

**Tested by running the shipped functions, not a C# copy.** `CubemapReprojectionTests` (Node)
imports this file with `importlib` under a numpy + Pillow interpreter (`PythonNumpyFact`,
`INFERHUB_TEST_PYTHON` overrides the probe; CI installs both so it runs there) and feeds it a
**direction-coded panorama**: every pixel's colour is its own view direction, so a cube pixel decodes
back to where it was sampled from. The tests check each face centre, where each face's top and right
edges point per the GL table, and the join on −X only. A mirrored +X face fails exactly one of them,
which was checked by mutation before the test was trusted. The echo worker returns a plain
strip-shaped raster, so the mesh tests cover the route and never the arithmetic.

> **What was *not* established:** a real `qwen-360` render cut on a card, and a strip opened in a
> real engine or viewer. The orientation is pinned to the GL table, not checked by eye. The console's
> 360° viewer shows a `cubemap` job flat, with its "not a panorama" note, which is accurate for a strip.

### Phase 90 (a named voice fetches itself, and the first one is Bulgarian on a CPU)

**Asked for: a smaller Bulgarian TTS than 84's.** `rhasspy/piper-voices` now has
`bg_BG-dimitar-medium`: a 63 MB Piper voice under MIT, trained on CC0 data and fine-tuned from
`lessac`. It runs in `:tools` on a CPU. On this box it synthesised 5.2 s of speech in 1.5 s, and
espeak-ng phonemised it as Bulgarian (`z d r a v ˈe j t e`). So the voice needed no engine work,
only a better way onto the box than 42's `docker exec … curl` of two files from `main`.

**D1 — Nothing is fetched unless it is named.** `Tools:Speech:Voices` → `INFERHUB_SPEECH_VOICES`,
empty by default, stated even when empty (48 D5's licence-grant shape). Phase 42's refusal to ship a
default voice is **kept**. A default voice is a default language. `Tools:AllowModelDownload` is
still the internet consent. With it off, `plan_fetches` logs the two pinned URLs, fetches nothing,
and the old drop-a-pair route still works for any voice.

**D2 — `python/voices/<id>.json` pins a commit and a byte count plus sha256 per file.** `fetch_voice`
writes `.part` files, verifies **every** file, and only then renames, `.onnx.json` last. A
substituted config therefore keeps its correct `.onnx` sibling out too, and a crash mid-rename
leaves an `.onnx` with no sidecar, which `voices()` already skips. The entry must describe exactly
`<id>.onnx` and `<id>.onnx.json`, so a catalogue file cannot land a voice under a name nobody asked
for. *Rejected:* `huggingface_hub`. It would be a dependency for two HTTP GETs, and its cache layout
is not the flat pair Piper loads. `HF_ENDPOINT` is honoured, because it is the name an operator
behind a mirror already knows.

**D3 — Declared when it lands, with no restart.** It is `diffusion_worker.py`'s v3.14.1 shape: the
handshake carries `fetching`, and each landing or failure re-declares. That is also what keeps an
on-demand node from stopping the worker mid-download (v3.52). A solo caller naming a voice still in
flight gets `invalid_request` saying so. The hub never routes there, because it is not declared yet.

**D4 — A voice id is a file name.** `[A-Za-z0-9_-]+`, refused at boot by `ToolOptionsValidator`
naming the key, and again by `catalogue_entry` (48 D5's two locks).

**Tested by running the shipped worker.** `VoiceCatalogueTests` (Mesh, `PythonWorkerFact`, since the
fetch path is stdlib only) serves made-up pairs from a local `http.server` via `HF_ENDPOINT`. The
tests cover a matching pair landing, a mismatched config keeping both files out, the plan's refusals
by reason, and the real worker process declaring `fetching` then the voice. Two mutations were
checked: renaming before verifying, and not declaring `fetching`. Each turns a test red.
`Dockerfile.tools` / `Dockerfile.all` run `catalogue_entry` over every shipped entry at build time.

> **What was *not* established:** how the voice sounds to a Bulgarian ear. It is a medium-quality,
> single-speaker Piper voice, and `bg-tts-v5` (84) remains the better one for a box with a card.

### Phase 91 (a picture on a CPU in seconds, and a negative prompt that would be ignored is refused)

**Asked for: "something small for text to image".** `lcm-dreamshaper` is
`SimianLuo/LCM_Dreamshaper_v7`, a Latent Consistency Model of Dreamshaper 7 (an SD 1.5 fine-tune).
It has `sd15`'s 0.86B UNet, needs 4 steps, and runs with no unconditional pass. It was measured
through this worker's own `fetch` and `_from_pretrained` under the pinned `torch 2.9.1+cpu`: 4.27 GB
on disk, 512² in 27 s at the manifest's 4 threads, 9.2 s at 16 and 5.9 s at 32. The picture was
looked at, and it was the lighthouse that was asked for.

**D1 — The licence declared is the inherited one.** The repo is tagged MIT; the weights are
distilled from two CreativeML OpenRAIL-M models whose use restrictions travel with derivatives. The
stricter reading is the true description. Both are permissive here, so nothing is gated.

**D2 — A negative prompt that cannot act is refused, never ignored. This is the load-bearing one,
and it was found by running the model, not by reading it.** The first draft assumed LCM's pipeline
would raise `TypeError` on `negative_prompt`, which the worker's retry then *dropped* along with the
progress callback. The pinned wheel showed something worse: LCM's `__call__` takes `**kwargs` and
**swallows it with no error at all**. Then the same question was asked of the rest of the catalogue,
and every pipeline gates its unconditional pass on `guidance > 1` (`do_classifier_free_guidance`;
`true_cfg_scale > 1` for Qwen and FLUX). So **`sdxl-turbo` at its default 0.0 had ignored every
negative prompt since v3.16**, and `flux-schnell`, whose recipe never sets `true_cfg_scale`, always
had. `resolve_negative(recipe, payload, guidance)` refuses before the model loads, on generate,
edit and video. It refuses on `"negativePrompt": false` (`lcm-dreamshaper`, `flux-schnell`) or on
`guidance <= 1`, and the refusal says what would make it act. `without_unsupported` replaces both
retries and drops only the callback. *Rejected:* inspecting the pipeline's signature. LCM's says
yes through `**kwargs`, so the recipe is the only place the fact can live.

**D3 — `guidance` keeps its name on an LCM and changes its meaning.** It selects the distilled
w-embedding (8.0 is upstream's); there is no second forward pass behind it. The recipe's notes say
so, and `guidanceParameter` stays absent because the argument is still `guidance_scale`.

**Tested by running the shipped worker's functions.** `NegativePromptTests` (Node,
`PythonNumpyFact`) cover both refusals, the turbo default, Qwen passing at 4.0, the retry that
keeps the negative prompt, and the CPU offer. Three mutations turn a test red: removing the recipe
check, removing the retry's refusal, and loosening `<= 1`.

> **What was *not* established:** `lcm-dreamshaper` on a card (`vramMiB` 3500 is arithmetic), a
> run through the published `:diffusion` image, and `sdxl-turbo` / `flux-schnell` actually ignoring a
> negative prompt in a render. Those two were read from the pinned source, not generated.

### Phase 92 (editing on a CPU: an LCM edits without a mask, and is billed for every step it runs)

**The follow-on 91 named as a non-goal.** `lcm-dreamshaper` declares `edit` and `variation`.
`AutoPipelineForImage2Image.from_pipe` derives `LatentConsistencyModelImg2ImgPipeline` over the
same UNet (`i2i.unet is pipe.unet`), so there is no second load. It was run through the worker's
own `edit()` on the pinned wheel at 16 threads: a 512² edit or variation took ~10 s, and the
pictures were looked at. The default strength 0.75 was chosen from them.

**D1 — `edit` covers both inpainting and img2img, and an LCM has only the second.**
`AutoPipelineForInpainting` has no `lcm` entry, and `from_pipe` raises `ValueError`. The recipe
says `"inpaint": false`, and `require_inpaint` refuses a masked edit **before `load()`** (8 ms,
against `derived_pipeline`'s refusal after a 4 GB read). *Rejected:* a third capability kind for
inpainting. The router would then need to know about masks, and `capability_frames`' one-split
argument (50 D1) holds only while the split is about what a model *is*, not what a request carries.

**D2 — The bill is what ran, and an LCM runs every step. This is the load-bearing one, found by
counting callbacks.** `edit()` billed `int(steps × strength)` (50 D3), which is right for every
SD-family scheduler. `LCMScheduler.set_timesteps` uses strength to pick the *start* (timesteps
499→139 at 0.5, 239→59 at 0.25) and runs all of `steps`. The old arithmetic billed 2 for 4 and
sent progress frames reading 3 of 2. That was reproduced on the real pipeline by turning the flag
off. `"strengthKeepsSteps": true` → `edit_steps()` returns `steps`. *Rejected:* keying on
`recipe["pipeline"]`. A fact about a scheduler is a recipe fact, the same way 91 D2 put
`negativePrompt` there.

**D3 — `run_batch` counts the callbacks and logs a mismatch; it does not correct the bill.**
The first progress frame already carried the total (55 D6), so a corrected payload would disagree
with the frames the client watched. The log (`STEP COUNT MISMATCH`, naming the pipeline class) is
what turns the next unmeasured family into a line in the node's log rather than twelve releases of
wrong metering.

**Tested** by `CpuImageEditTests` (Node, `PythonNumpyFact`), which drives `edit()` and `run_batch()`
with a stand-in `torch` and a pipeline that fires a chosen number of callbacks. Three mutations each
turn exactly one test red: ignoring the flag, skipping `require_inpaint`, and silencing the
mismatch check.

> **What was *not* established:** an LCM edit on a card, and the published `:diffusion` image doing
> one. Both are checked in the release notes, not here. **Looked at, not fixed:** a variation at the
> default 0.75 keeps the palette and the coastline and *replaces the subject*. The test lighthouse
> came back as a castle. With no prompt to hold it, strength alone decides how much survives.
> Callers who want the same subject should send a lower `X-InferHub-Image-Strength`.

### Phase 164 (a worker run natively on Windows answers its first request) — also load-bearing

**D1 — On Windows, `Worker.run()` reads the protocol from a private copy of the pipe and leaves NUL
on the standard input. This is the cause 80 D5 and 84 D4 worked around, fixed once for every
worker.** Measured with a Python driver over pipes and `faulthandler` on a timer: while the read loop
sits in `readline()` — a synchronous `ReadFile` on the stdin pipe — `GetFileInformationByHandleEx`
on the standard input waits until that read returns (`GetFileType`, `fstat`,
`GetFileInformationByHandle`, `GetConsoleMode` and `PeekNamedPipe` do not). numpy's OpenBLAS is built
with mingw, whose runtime asks the standard handles that question while it loads; so a request
thread importing numpy (Piper, Whisper, anything on onnxruntime) sat in `LoadLibrary` until the next
frame arrived — the node's cancel, 300 s later (163's "not investigated"). `_protocol_stdin` dups fd
0 (not inheritable), points fd 0 and `SetStdHandle(STD_INPUT_HANDLE)` at NUL, and reads the copy with
`sys.stdin`'s own encoding. Both halves are needed — measured: the copy alone or the redirect alone
still hangs. Only the real `sys.stdin` is moved; a stream a caller passes is not; Linux is untouched.
A child process a worker starts no longer inherits the protocol pipe as its stdin either.
**Rejected: 80 D5's module-scope imports in Piper and Whisper** — two workers fixed and the next one
written by an operator left to find it. **Rejected: an overlapped pipe from the node** — Python's
synchronous `ReadFile` on an overlapped handle is not defined. 80 D5's and 84 D4's boot-time imports
stay: they make `ready` mean ready. `PythonWorkerProtocolTests.ARequestThreadAskingTheStandardInputIsNotHeldByTheReadLoop`
(echo's `ask-stdin`) is red on Windows with D1 removed, and passes trivially on Linux.

**D2 — Whisper on a card proves the CUDA runtime at load with one second of silence.** Found by
running D1: on a box whose driver sees a card and has no CUDA 12 runtime, CTranslate2 on Windows
loads cuBLAS on the first *encode*, not in `WhisperModel(...)` as on Linux — so the load-time CPU
fallback never ran, the first request failed naming `cublas64_12.dll` and the second hung inside the
library until the hub's deadline. The silence makes the runtime load where the fallback catches it.
**Rejected: catching per request and reloading** — the second call hangs, so there is no second
catch. Costs one short encode on a first load on a working card.

### Phase 188 (a new video catalogue: a clip from a picture, a clip with sound, 720p on one card) — also load-bearing

**D1 — The pins move together, and every recipe already shipped is rendered again.** `diffusers` 0.44.0 is the first
pin with `Kandinsky6TI2VAPipeline`, the MMAudio sound decoder and the Wan 2.2 VAE. It needs `huggingface-hub>=1.32`
and `safetensors>=0.8`, and `transformers` 4.57 caps the hub below 1.0 — so `transformers` went to 5 and `peft`,
`accelerate` and `bitsandbytes` followed. `torch` stayed at 2.9.1: everything asks for `>=2.6`, and an engine bump
nobody needed is a second variable in the same release. **Rejected: a second venv or a second image for the new
models** — two copies of 46 D9's image, and the old recipes would never be checked against the new libraries. The
track said 0.43; 0.44 was current the day the phase started and carries the same pipelines.

**D2 — A picture in is OpenAI's `input_reference`, on the route that exists.** `POST /v1/videos` reads JSON as before
and multipart when the body is a form; both go through one parser in `VideoRequests.cs`, so a hub and a solo node
refuse identically (57 D7). The part travels as `image` (42 D5) and the payload says `has_image: true` — said, not
inferred from a file count, as an edit's `has_mask` is. A picture named in a JSON body is a 400 naming
`input_reference`, not dropped: a clip that started somewhere else would read as a model that cannot follow one. A
cloud video route refuses a picture for the same reason. **Rejected: a route of our own, and a kind `video-image`** —
a picture is an input to the `video` kind; 189's `video-edit` is a kind because a *clip* goes in.

**D3 — `animate` is an operation; `animatePipeline` names the class derived over the loaded one.** Wan 2.2's one set of
weights serves `WanPipeline` and `WanImageToVideoPipeline`, so the second is derived over the loaded components, as
50 D1's edits are — no second copy on the card. Kandinsky 6 takes `image=` on its own pipeline. The worker
centre-crops the picture to the clip's aspect before the pipeline resizes it: a pipeline stretches without asking,
and a stretched face is not an error. The picture is read and cropped **before** the load, so a file that is not a
picture costs nothing but the refusal.
**Not `from_pipe` (found by running it):** diffusers 0.44's `from_pipe` ends with `.to(dtype=...)`, float32 by
default — it cast Wan 2.2's bf16 transformer to fp32 and the job sat at step 0 on a full card. `derive_pipeline`
builds the class from the same modules and config (`expand_timesteps`) and never casts.

**D4 — Sound is laid over the picture by the ffmpeg 57 D2 already pinned.** `diffusers.utils.encode_video` imports
PyAV, a second encoder beside the static one. The worker writes the mono waveform as 16-bit WAV with the standard
library (clipped, not scaled) and runs `-c:v copy -c:a aac -shortest`. A recipe says `"audio": true`; a pipeline that
returns no waveform for it fails the job — the caller chose that model for its sound.

**D5 — `cpuOffload` is the second declared exception to resident weights** (41 D4 / 48 D2; quantized recipes were
the first). Kandinsky 6's Qwen2.5-VL encoder (16.6 GB) and transformer (6.4 GB), and Wan 2.2's UMT5 (11 GB) and 5B
transformer at 720p, do not fit a 24 GB card together. The encoder runs once per clip. `vramMiB` is the peak
**measured with offload on**. **Rejected: nf4 on the encoders** — it changes what the prompt means to the model, and
nobody here has measured how much.

**`fixedGuidance`** refuses any other guidance before the load: Kandinsky's PiFlow scheduler raises at anything but
1.0, after the weights are in.

### Phase 189 (video to video: a clip restyled, edited under a mask, or extended) — also load-bearing

**D1 — `video-edit` is a kind of its own, declared for a video recipe whose `operations` name `restyle`, `inpaint` or
`extend`.** 50 D1's argument: the router keys on `(kind, model)` (40 D1), and a model that edits clips must never be
sent a clip to make from text. `capability_frames` sends a fourth frame, empty included, and only when the node can
encode (57 D2). `CapabilityKinds.IsVideo` answers for both kinds, because the job surface, the console and the licence
gate treat an edit as a video. **Rejected: a flag on `video`.**

**D2 — Restyle hands VACE the source frames at `restyleConditioning` (0.5), found by rendering it.** At VACE's default
strength the source frames are a control the model has to match. The first 81-frame restyle came back as the dragon
clip with its colours pushed, motion and style both kept. A 2-second clip was then rendered at five settings and
watched. Edges (a Sobel map) gave glowing contours, and grey frames (VACE's colourisation task) gave the source back
recoloured. RGB at 0.5 changed the palette and the texture and kept the dragon whole. At 0.4 the tail became a flower,
and at 0.3 the wings turned to smoke. **An inpaint keeps full strength**, because the pixels outside the selection are
meant to come back as they were. **Rejected: a caller's strength header** — nobody has measured a range that is safe
beyond these five points.

**D3 — The node decodes with the ffmpeg 57 D2 pinned, and every refusal comes before the load.** ffmpeg picks frames by
time (`fps=`), so a 30 fps phone clip is not slowed down. It crops to the clip's aspect before scaling (188 D3, in the
decoder), so only frames of the size the model takes reach memory. The worker refuses a mask of another size, a source
longer than the longest offer by more than half a second when no `seconds` is named, an unoffered extension, and an
extension source over 60 s. It refuses each one by name and costs nothing but the refusal. The sound is the source's,
mapped with `1:a:0?`, so a silent source gives a silent clip.

**D4 — The mask is OpenAI's convention, the clip's size, and then the frames' own crop, scaled NEAREST.** It is
`to_inpaint_mask` (50 D2), and it stays two colours. A grey edge would half-select. The selection is grey 128 in the
conditioning frames and white in VACE's mask, which is what upstream trained on.

**D5 — An extension renders `context + frames` and returns the stitched clip, billed on what it denoised.** The last 17
source frames are kept (mask black) and 64 grey ones follow (mask white): 81, on the 4k+1 grid. A recipe whose window is
off the grid is withdrawn, because the pipeline would round it and the stitch would gain or lose a frame. The answer is
the whole source at the recipe's rate and size, then the new frames. `denoisedFrames` reaches `VideoRenderer`, so
re-encoding the source costs no megapixel-steps.

**`cpuOffload` again, for 188 D5's reason, measured.** With every component resident, the 81-frame restyle peaked at
23.5 GB on the card, its edge. With offload it peaked at 16.0 GB in the same 705 s. A test script with everything
resident and no VAE tiling ran at 100% and 181 W for 20 minutes on 33 frames, without an error. That is how Windows
behaves when it spills into shared memory. With offload the same 33 frames took 3 minutes. `vramMiB` is 15 500, because the three 81-frame runs peaked
at 15 965–16 054 MiB with about 0.9 GB held by other programs.

**Inpaint fills; it does not add.** A mask over a stream came back as water, and a mask over a flowered bank came back
as grass, both with no seam, while lava and a campfire named in the prompt never appeared (three tries, guidance 5 and
8). The docs say "remove or replace with background". **Rejected: lowering the inpaint's conditioning** as restyle
does, because the pixels outside the mask are the half that worked.

> **What was not established:** the 14B VACE, a moving mask, a portrait source, and a long extension's objects (a paper
> boat changed shape over four new seconds; the scene and the light carried on). "Watercolour" came through as paint:
> 1.3B restyles palette and texture, not a named medium. The sound was checked as a stream that is present (a 440 Hz
> tone source, AAC under the new picture), not listened to.

### Phase 190 (one long clip, many machines: the plan, a segment's window, the join)

The hub's half — when a clip is planned, re-sending a segment whose node was lost, the meter — is
`src/InferHub.Coordinator/Services/CLAUDE.md`, phase 190. `operation: "plan"` and `"join"` arrive only from a hub with
`Images:Video:Segments` on; no route sends them.

**D2 — The node plans the cut, because only the node has the recipe and the clip's length.** `plan_clip` probes the
source (no frame decoded, no model loaded) and refuses there whatever a segment would refuse — an unknown operation, a
guidance the recipe does not take, a mask of another size — so a bad request fails before a segment is sent anywhere.
`plan_segments`: every segment is the longest offer, `start += frames - overlap`, the last one moved back to end on the
clip's last frame (more overlap, never a short piece). Up to 189's longest offer plus half a second is `whole`.
`segmentOverlap` per recipe, default 8 frames (half a second at 16 fps). More than the hub's `max_segments` is refused
naming both numbers. **Rejected: reading the mp4's duration in C#** — a container parser in the hub for one number, and
the recipe's frame grid would still be unknown.

**D3 — A segment is the whole source plus `start_frame`, picture only.** `read_clip(start=)` picks frames with `trim`
after `fps`, so frame N of a segment is frame `start_frame + N` of the timeline the plan counted; a seek by seconds lands
on whichever frame the container's index is nearest. A window up to two frames short (the plan counts from the
container's duration, the decoder from the stream) is padded with its last frame; more is refused before the load. No
sound: it is laid once, over the joined clip, so it is never cut with the picture. **Rejected: a cut step that ships each
node only its piece** — a cut needs a node and a round trip, and the source is already under `Tools:MaxAttachmentBytes`.

**D4 — The join puts every segment in the first one's colours, then crossfades each overlap.** Found on the GPU rig:
two restyled segments of one clip, one seed and one prompt, came back in two palettes — warm amber, then cold blue — and
the crossfade alone made that a half-second dissolve between two looks. `match_colour` gives each segment a per-channel
gain and bias that match its overlap frames' mean and spread to the segment before it (already matched, so the chain
ends at segment 0); the gain stays within 0.5–2, and a flat overlap keeps a gain of 1. Then a frame one segment covers is
that segment's; a frame several cover is their mix, each weighed by its distance to its own nearest edge
(`blend_weights`). For two that is the linear crossfade, `(t - later_start + 1) / (overlap + 1)`, so no shared frame is
either segment alone; for a short clip whose last segment reaches back over two, all three are weighed (the first cut
mixed only the outer two; seen in the rig's plan, 0, 25 and 31 over 64 frames, not in a clip). Two segments are held at a time, frames are piped to the encoder as they
are made, and `keep_sound` lays the source's sound over the result. No model is loaded. **Rejected: starting each segment
from the last frames of the one before** — that is an extension, a chain, and the segments would no longer run at once.

### Phase 191 (lip sync: a clip and a voice in, the clip as long as the voice with the mouth following it) — also load-bearing

The route, the request and the hub's join are `LipSyncRequest.cs` and 190's segmented clip; the one hub change is in
`src/InferHub.Coordinator/Services/CLAUDE.md`, phase 191.

**D1 — `lipsync` is a kind of its own** (189 D1's argument): `capability_frames` sends a fifth frame, empty included, and
only when the node can encode (57 D2). A recipe says `"media": "lipsync"` and has no `pipeline`: it names `unet` and
`components` (vae, whisper, pose, parser), each pinned, each file checked against its sha256 before the recipe is declared.

**D2 — MuseTalk 1.5 ported onto this worker's pins, not an image of its own.** Upstream pins torch 2.0, diffusers 0.30 and
mmpose. Rebuilt from its pieces: the UNet from upstream's config (`torch.load(weights_only=True)`), one pass at timestep 0,
fp16 on a card; `sd-vae-ft-mse` (the masked lower half and the whole reference, `latent_dist.mode()`); Whisper-tiny's
encoder states, five layers, two frames either side; DWPose as ONNX on `onnxruntime` (whole frame, then again on the face
box); BiSeNet in upstream's `jaw` mode, vendored in `lipsync_bisenet.py` (MIT) without its ImageNet download.
`onnxruntime` is `:tools`' pin, because `Dockerfile.all` puts both requirement files in one venv. **Rejected: the roadmap's
sixth image** — a second torch beside this one, for a model that needed two small packages. `lipsync.py` is imported by
the worker, so the readiness marker, the licence gate and the VRAM budget are the ones every recipe passes (57 D2).

**D3 — The answer is as long as the voice.** Frame `i` takes source frame `cycle_index(i)` (forwards, then backwards:
upstream's loop, no jump cut). Before the load: a voice over `maxVoiceSeconds`, a frame over `maxSourcePixels`, a voice
shorter than one frame; after the read, a clip with more frames than `maxSourceBytes` holds (3 GiB decoded) and, after the
face pass, a clip with no face at all. A frame with no face is the clip's own, is not billed (`denoisedFrames` counts
faces), and the answer warns how many. **Rejected: time-stretching the clip to the voice** — a face that moves at the wrong
speed is the plausible non-failure 58 D1 keeps refusing.

**D4 — Two grants and a stated consent.** `INFERHUB_IMAGE_LIPSYNC` (from `Tools:Image:LipSync:Enabled`) is checked in
`offered()` and again in `lip_sync()` (48 D5's two locks), and the licence `musetalk` is not permissive: MIT code and
weights, training data whose commercial terms are the operator's. `consent` must be JSON `true` on every payload — the
whole, the plan, each window and the join — or it is `invalid_request` before anything is read.

**D5 — Every answer says it was made by AI**, in `comment`, `description` and `ai_generated` of the mp4, segments too. A
label that a re-encode drops, not a watermark; whether it is enough under the EU AI Act is a lawyer's question.

**D6 — Segments meet end to end.** Frame `i` depends on its own source frame and its own slice of the voice, so `plan`
answers pieces of `segmentFrames` (250) with `overlap: 0`, a segment is picture only (marked), and `join` is ffmpeg's
`concat` with no re-encode, then the voice muxed once. Measured on the rig: a 169-frame clip in three segments differed
from the whole render by ~1/255 a pixel, the level of two encodes, with nothing at the cuts.

**Run here, on a 3090 Ti, and watched:** a 480×832 portrait made by `wan-t2v-1.3b` and a 10.6 s synthetic voice (SAPI).
Load 11 s (1.9 GB), 169 frames in 15 s, peak 3.0 GB; every frame faced; teeth and a closing mouth on the words. Measured by
the inner-lip opening against the voice's loudness: r = 0.48 at zero shift (0.05 for the unsynced clip), quiet frames
0.011 against loud 0.037.

> **What was not established:** a real person's face, a real voice, a side view, several faces, and a clip a person
> would call good rather than plausible. The beard and the lower face come back slightly softer (a 256-pixel crop; D7 is
> the owner's remedy). The CPU path and Linux ran only as the published image's check.

**D7 (v3.152.1) — The soft mouth is sharpened only when the owner asks, and off is v3.152 byte for byte.**
`Tools:Image:LipSync:Sharpen` (0..1, default 0) reaches the worker as `INFERHUB_IMAGE_LIPSYNC_SHARPEN`; above 0 the
recipe's `sharpen` component (GFPGAN v1.4, a Hugging Face mirror of TencentARC's release file, pinned by revision and
sha256) joins `components_of`, so it is fetched, verified and proved like every other part, and the readiness marker
gains `-sharpen` so turning it on fetches again rather than failing the first request offline. Each 256x256 crop goes
through GFPGAN at 512 in fp32 with the checkpoint's **stored noise** (fresh noise per frame shimmers) and is mixed back by
the strength; the paste then scales down rather than up. The architecture is **vendored** in `lipsync_gfpgan.py`
(Apache-2.0), checked identical to spandrel's to 0.0 on the same input. **Rejected: `spandrel` as a dependency** — a new
package for 250 lines of torch the checkpoint fully determines, BiSeNet's precedent. **Rejected: sharpening by default**
— GFPGAN paints a face it imagines; an owner who wants the model's own output must get it. Measured: 0.7 on the 169-frame
clip, +335 MiB peak, 22.5 s against 16.2, r = 0.49; the mouth's frame-to-frame change rose from 4.4 to 5.8 grey levels,
which is more detail moving and may be some shimmer — no shimmer was visible.
