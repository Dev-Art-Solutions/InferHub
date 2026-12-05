# InferHub v3.124.0: a sealed node's tool workers get their weights through the coordinator

Phase 163. Since v3.82 a sealed node (`Node:Sealed`) has downloaded everything through its coordinator's relay: Ollama
pulls, Hugging Face links, the catalogue, node releases. Its tool workers were the exception. `Tools:AllowModelDownload`
was refused at boot, so Whisper, Piper, the reranker and the picture models ran only on weights somebody copied onto the
box by hand. The `:tools`, `:diffusion` and `:all` images set that key true, so a sealed node on those images would not
start until an operator set it false.

## What changed

- **On a sealed node with a coordinator, `Tools:AllowModelDownload` means "through the coordinator".** It is no longer a
  door. Without a coordinator (`Coordinator:Enabled=false`) it is still refused, with a sentence that says so.
- **A Hugging Face endpoint on the node's loopback.** The node gives its workers
  `HF_ENDPOINT=http://127.0.0.1:{port}/{key}`. Every Hugging Face library, and Piper's own voice fetch, already reads
  that variable, so no worker changed. The node forwards each GET or HEAD (`Range`, `Authorization` included) to
  `/node/relay/hf/…` through its own HTTP client, which adds the enrollment secret and the certificate proof. **The
  secret never reaches a Python process.** The random key in the path keeps other processes on the machine from
  downloading through the node's enrollment. A path with `..`, encoded or not, is refused. Workers are also told
  `HF_HUB_DISABLE_XET=1`.
- **The relay's cache and supply apply.** With `Relay:Cache`, the second node gets its weights from the hub's disk. Under
  `Relay:Supply:Only`, a worker's error names the fix: `… is not supplied by this coordinator … an admin supplies a model
  with POST /api/admin/supply`. huggingface_hub carries the endpoint's `X-Error-Message`, and the endpoint sends
  `X-Error-Code: RepoNotFound`, which every version tried re-raises instead of hiding. Piper logs the same sentence.
- **Hub: the relay now returns what Hugging Face says on the first hop.** A resolve redirects to a CDN. The relay follows
  that redirect, so it used to answer with the CDN's headers, which lack `X-Repo-Commit`, `X-Linked-Etag` and
  `X-Linked-Size`. huggingface_hub refuses a HEAD without `X-Repo-Commit`, so **every `hf_hub_download` through the relay
  failed** (measured on 0.36 and 1.32). The relay now takes those three headers from the first hop, on a cache hit too.
  A node on 3.82+ gets this from its hub with nothing changed on the node.
- **Hub: a supplied repository's file list carries `lfs.pointerSize`.** Without it `snapshot_download` failed with
  `KeyError: 'pointerSize'`. The value is the exact size of the git-lfs pointer (133 for `faster-whisper-tiny`'s
  `model.bin`, as huggingface.co answers).
- **Fixed: transcription in the `:tools` and `:all` images.** The 3.123 images resolved PyAV 19.0.2, which removed the
  `metadata_errors` argument that faster-whisper 1.2.1 passes, so **every transcription failed with a `TypeError`**.
  `av==18.0.0` is now pinned in `python/requirements-tools.txt`, and both Dockerfiles decode a wav at build time, so this
  fails the image build rather than the first request.
- A deployment that changes no config behaves as v3.123. A node that is not sealed never opens the endpoint.

Zero new `PackageReference`; `InferHub.Shared.csproj` is still empty.

## Checked live

The published `inferhub-node:3.123.1-tools` image with this node's build layered on (and `av==18.0.0`), `Node:Sealed=true`,
behind a coordinator from source:

- **Live relay:** Piper's `bg_BG-dimitar-medium` voice (63 MB, sha256 checked by the worker) and `whisper-tiny`'s weights
  (`snapshot_download`, huggingface_hub 0.36.2) came through `/node/relay/hf/…`. A Bulgarian sentence was spoken through
  `/v1/audio/speech` and transcribed through `/v1/audio/transcriptions`.
- **`Relay:Supply:Only`:** both workers were refused, and both errors named `POST /api/admin/supply`. Once both models
  were supplied, a fresh container fetched both from the supply, spoke, and transcribed the sentence back in 4.8 s.
- **huggingface_hub 2.6.0** beside the image's 0.36.2, through the same endpoint: a supplied `snapshot_download`
  succeeded, and a not-supplied repository raised `RepositoryNotFoundError` with the hub's sentence.
- **Before the fix**, huggingface_hub 0.36.0 and 1.32.0 against the relay directly: `config.json` downloaded and
  `pytorch_model.bin` failed with "missing the 'X-Repo-Commit' header". After it, both succeeded, live and from the cache.

Tests: `SealedRelayMeshTests` (a fake Hugging Face that redirects to a CDN naming nothing; the HEAD through the loopback
and the relay carries the first hop's names, and the test fails with the relay change removed; the fake never sees the
secret; no key gives a 404; `Supply:Only` sends `RepoNotFound` and the sentence; dot segments are refused),
`SealedModeTests`, `RelaySupplyTests`.

## Not established

- **The picture models through the endpoint were not run live.** They use the same `huggingface_hub` calls as Whisper,
  which was. The reranker was, on the published image, and failed. That is v3.124.1, below.
- **Native Windows workers** (Piper, Whisper run from a venv on Windows) answered nothing for 300 s on a first request,
  with or without `Node:Sealed`. This was not investigated: the images are Linux, and so is every check above.
- In the full suite, `SoloTextJobTests.UnderPersistenceFileTheNextProcessReadsTheAnswerAndFailsWhatWasCut` failed once
  under load and passed three times alone. This phase does not touch it.
- `bg_tts` downloads nothing, so it gains nothing. A worker that downloads with its own HTTP code and ignores
  `HF_ENDPOINT` reaches nothing.

## Published image check

`inferhub-coordinator:3.124.0` and `inferhub-node:3.124.0-tools` (revision `f34ad53`) from GHCR, on one Docker network,
with `Node:Sealed=true` and a volume on each:

- The voice came through the relay. `/v1/audio/speech` answered, and `/v1/audio/transcriptions` turned the sentence back into
  text with `whisper-tiny` fetched through the relay. Transcription works again in this image (the PyAV pin).
- **A graceful stop** (`docker restart`) brought the endpoint back on a new port and key. `whisper-base`, not yet on disk,
  was fetched through it and transcribed the sentence.
- **A kill** (`docker kill`, `docker start`) did the same. Then **the reranker failed**:
  `ms-marco-minilm-l6` is `cross-encoder/ms-marco-MiniLM-L-6-v2`, which Hugging Face has renamed. A renamed repository
  answers with a relative redirect to its new name, naming nothing, so the relay returned no `X-Repo-Commit` and
  transformers reported "no file named pytorch_model.bin". **Fixed in v3.124.1.**
