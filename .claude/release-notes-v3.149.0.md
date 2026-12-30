# InferHub v3.149.0: a clip from a picture, a clip with sound, 720p on one card

Phase 188, the third of the video track. Until now `POST /v1/videos` made a silent clip from text, and the only 720p model in the
catalogue does not fit a 24 GB card. This release adds OpenAI's own field for a picture to start from, a model that makes sound with
the picture, and a 720p model that runs on one 24 GB card. Both new models were run on a 3090 Ti and the clips looked at before they
were added.

## What changed

- **A clip can start from a picture.** Send `POST /v1/videos` as `multipart/form-data` with the picture in `input_reference`, the
  field OpenAI's Videos API already has. The JSON body works as before. The picture is centre-cropped to the clip's shape and scaled
  to its size, so a portrait photo for a landscape clip loses its top and bottom instead of being squashed. A model that cannot start
  from a picture refuses it and says what it can do; a picture named in a JSON body is a `400`; a Google model behind a cloud
  provider refuses a picture for now. The console's Video panel has a "From picture" field.
- **`kandinsky6-lite`** (Kandinsky 6.0 Lite, distilled, MIT): text or a picture to a 5-second clip at 864×480, 24 fps, **with
  sound** — 44.1 kHz, laid over the picture as AAC. 10 steps, guidance 1.0 only: it refuses another guidance and any negative prompt
  before it loads.
- **`wan2.2-ti2v-5b`** (Wan 2.2 TI2V 5B, Apache-2.0): text or a picture to a 5-second clip at **1280×704**, 24 fps, on one 24 GB
  card.
- **Recipes have five new fields**: `animate` in `operations`, `animatePipeline`, `audio`, `cpuOffload` and `fixedGuidance`. Both new
  recipes keep their text encoder off the card between prompts (`cpuOffload`); their `vramMiB` is the peak measured that way.
- **The `:diffusion` image moved to `diffusers` 0.44, `transformers` 5** and with them `accelerate`, `safetensors`, `peft` and
  `bitsandbytes`; `torch` stays at 2.9.1. `torchvision` 0.24.1 is new, because Kandinsky's text encoder needs it (below), and the reranker's
  `sentence-transformers` moves from 3.3.1 to 6.3.0 so the `:all` image can hold both.

## Upgrading

Nothing changes for a request without a picture: its payload to the worker is v3.148's byte for byte. A v3.148 worker given a
picture would not read it; the picture only reaches a worker whose recipe declares `animate`, and those ship in this image.
The first pull of each new model is large: about 27 GB for `kandinsky6-lite` and 34 GB for `wan2.2-ti2v-5b`.

## Found by running it

- **Kandinsky's text encoder needs `torchvision`, and the image did not have it.** `transformers` loads the Qwen2.5-VL processor
  through `Qwen2VLVideoProcessor`, which raises during the background load, so the recipe never became offerable and the node said
  only that it could not fetch it. Pinned, and the image now builds the processor at build time.
- **`diffusers`' own way of deriving the picture pipeline would not fit.** `from_pipe` casts every module it hands over to one
  dtype, float32 unless told otherwise: Wan 2.2's bf16 transformer doubled, the card filled and the job sat at step 0. The worker
  now builds the picture pipeline from the same modules itself and never casts them.
- **The `:all` image would not have built.** It installs the tool and diffusion requirements together, and
  `sentence-transformers` 3.3.1 (reranking) caps `transformers` below 5: pip refuses the pair. The reranker moves to
  `sentence-transformers` 6.3.0, the line written for `transformers` 5; on 5.27.1 both `ms-marco-minilm-l6` and
  `bge-reranker-base` score a relevant passage above an unrelated one. `:all` now asserts the same imports and classes as
  `:diffusion` at build time.
- **The first clip after a load is much slower than the next.** `kandinsky6-lite`: 675 s for the first clip (207 s before the first
  step, 346 s of decode), 256 s for the second (40 s, ten steps of 14 s, 82 s).

## Tests

`VideoCatalogueTests` (7, the worker run with a stand-in torch): both recipes declared under `video` with `animate`; a portrait
picture cropped, not stretched, to 1280×704 and sent through the derived pipeline; no picture, no derived pipeline; a picture for a
recipe without `animate` refused before the load; guidance 5 refused for Kandinsky before the load; the waveform handed to the
encoder at 24 fps and 44.1 kHz, and a missing waveform failing the job; the WAV written 16-bit mono, clipped; the picture pipeline built from the same modules, none re-cast. `VideoContractTests`
(+5): the form parses like the JSON and carries the picture as `image` with `has_image`; a form without a picture makes the JSON's
payload; a picture in JSON refused; the JSON fields read exactly as before. Mesh: a PNG sent as `input_reference` through a hub and
through a solo node reaches the echo worker, a non-picture is the worker's refusal. Whole slice: Shared 682 passed; Node 891 passed, 3 skipped (with the Python tests on); Coordinator 1455 passed, 59 skipped; Mesh 673 passed, 3 skipped and one failure in `SoloTextJobTests` (text jobs, not touched here) while a render held the machine, which passed when run again.

## Checked live, from source (the image built from this commit)

A solo `:diffusion` node built from this commit, on the 3090 Ti, with 0.7–3 GB of the card held by other programs:

| | Clip | Wall | Peak on the card | Looked at |
|---|---|---|---|---|
| `kandinsky6-lite`, text | 121 frames, 864×480, 5.04 s, AAC 44.1 kHz mono | 675 s (cold) | 23 744 MiB | A fisherman mends a red net on a pier at dawn; gulls cross the sky from frame to frame, the pier holds still. The sound is not silence or flat noise: broadband wash with two harmonic bursts near 2 kHz |
| `kandinsky6-lite`, from a picture | the same, 1.3 MB | 256 s (warm) | 23 315 MiB | Frame 0 is the picture (a red dragon on gold coins in a cave). It opens its wings and lowers its head to the coins, as asked, and stays the same dragon. Low rumble with two broadband bursts |
| `wan-t2v-1.3b`, text (v3.148's recipe) | 81 frames, 832×480, 5.06 s, no sound track | 396 s | 19 661 MiB | The paper boat on wet cobblestones from v3.28, carried up the street. Generate 304 s against v3.28's 341 s |
| `wan2.2-ti2v-5b`, text | 121 frames, 1280×704, 5.04 s, no sound track, 828 KB | 1 150 s (load 51 s, generate 1 095 s) | 20 171 MiB | An old fisherman in a striped sweater hauls a red net on a pier; gulls lift off, the sea moves, the man and the pier stay the same from first frame to last |
| `wan2.2-ti2v-5b`, from a picture | 121 frames, 1280×704, 5.04 s, 3.4 MB | 1 152 s (load 57 s, generate 1 093 s) | 21 116 MiB, with 0.7 GB held by others | Frame 0 is the dragon picture cropped to 1280×704. The dragon lowers its head to the coins by the stream and spreads its wings; the cave, the stream and the dragon stay the same. The first attempt sat at step 0 on a full card (`from_pipe`, above) |

Refused on the live node before anything loaded: guidance 5 for `kandinsky6-lite`, 3 seconds for it (it offers 5), and a picture
named in a JSON body (`400`, `param: input_reference`).

## Checked on the published image

`ghcr.io/dev-art-solutions/inferhub-node:3.149.0-diffusion`, revision label `2465002` (this release's commit), pulled
and run as a solo node on the same 3090 Ti with the image's own recipes. It carries `diffusers` 0.44.0, `transformers`
5.27.1, `torch` 2.9.1 and `torchvision` 0.24.1, and offered all five recipes whose weights were on the box: `sd15`,
`sdxl-turbo`, `kandinsky6-lite`, `wan-t2v-1.3b`, `wan2.2-ti2v-5b`.

| | Result | Wall | Peak on the card |
|---|---|---|---|
| `sd15`, 512×512 | a lighthouse on rocks at sunset, as asked; looked at | 18 s with the load | — |
| `sdxl-turbo`, 512×512 | the same prompt, an oil-painted lighthouse; looked at | 46 s with the load | — |
| `kandinsky6-lite`, from the dragon picture, another seed | 121 frames, 864×480, AAC 44.1 kHz mono (mean −34.1 dB, max −17.5 dB). Frame 0 is the picture; the dragon spreads its wings and lowers its head, then the camera follows it down to the stream, more movement than was asked for, the same dragon throughout | 413 s (load 13 s, generate 395 s) | 21 607 MiB, with about 10 GB held before it started, partly the two picture models |
| `wan2.2-ti2v-5b`, from the dragon picture, seed 188 | **byte for byte the file the source build made** | 1 171 s | 21 233 MiB |
| `wan-t2v-1.3b`, seed 424242 | **byte for byte the file the source build made** | 402 s (generate 303 s) | 18 027 MiB |

All eight images of the release built, including `:all`, which would not have before (above); `:all` and `:tools`
import `sentence_transformers` at build time.

## Not established

- **Nobody listened to the sound.** It was measured (levels, a spectrogram), not heard. The clips are in the release check's output
  for anyone who wants to.
- `sd15`, `sdxl`, `sdxl-turbo`, `flux-schnell`, `qwen-image`, `qwen-360`, `lcm-dreamshaper`, `sd35-medium` and `cogvideox-2b` were
  not run on `transformers` 5 here; their weights are not on this box. Their pipelines are in the image and the image asserts every
  class a recipe names, but a model that fails at request time would not be caught by that.
- The 2–4 second lengths these models could make were not offered, because nobody watched them.
- The reranker was not run from the published `:tools` image: pulling it broke twice on this machine's Docker
  (`unexpected EOF`). It was run on the same library versions inside the `:diffusion` image, and `:tools` and `:all`
  import it at build time, which is all that is known about those two images.
- Rerank scores against v3.148's: the order was checked on the new library, not the numbers against the old one. A
  caller that compares raw scores across a release (rather than ranking with them) may see a different scale.
- Speed on a second machine. Other programs held 0.7–3 GB of the card during these runs; each peak above includes it.
