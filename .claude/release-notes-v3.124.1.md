# InferHub v3.124.1: a renamed Hugging Face repository through the relay

Found by the published-image check of v3.124.0. On a sealed node the reranker could not fetch `ms-marco-minilm-l6`.
Hugging Face has renamed that repository (`cross-encoder/ms-marco-MiniLM-L-6-v2` is now `…-L6-v2`). It answers a
download under the old name with a *relative* redirect to the new name, and that redirect names nothing. The relay took
the file's names (`X-Repo-Commit`, `X-Linked-Etag`, `X-Linked-Size`) from that first answer, so it had none.
`huggingface_hub` refused the file, and transformers reported "no file named pytorch_model.bin".

## What changed

- **The relay follows the upstream's own redirects first.** A relative redirect is the upstream's own (a rename), so the
  relay follows it. It stops at the first absolute one, the hand-off to the CDN, and takes the names from the hop before
  it. The relay reads `Location` as written, because .NET on Linux can parse `/a/b` as a `file://` URI.
- The relay cache (`Relay:Cache`) reads its sha256 from the same hop, so a renamed repository's files are now cached too.
- Coordinator only. Nodes need nothing new.

## Checked

- `SealedRelayMeshTests`: a fake Hugging Face answers an old name with a relative 307. The HEAD through the node's
  endpoint and the relay now carries the names, and the test fails without the change. The relay, cache and supply
  suites are green.
- The published `inferhub-node:3.124.0-tools` behind this coordinator (built from source, layered on the published
  3.124.0 image), sealed: `/v1/rerank` with `ms-marco-minilm-l6` fetched its weights through the relay and ranked the
  relevant document first (8.30 against −11.41).
- With `Relay:Supply:Only` on the same pair, `whisper-tiny` was refused with the admin's fix. After
  `POST /api/admin/supply {"huggingFace": "Systran/faster-whisper-tiny"}`, it transcribed the sentence.

## Published image check

`inferhub-coordinator:3.124.1` and `inferhub-node:3.124.1-tools` (revision `4a6e5f2`) from GHCR, on one Docker network,
with `Node:Sealed=true` and fresh volumes:

- `/v1/rerank` with `ms-marco-minilm-l6` fetched `cross-encoder/ms-marco-MiniLM-L-6-v2` through the relay (the hub logged
  each HEAD and GET under that name) and ranked "Sofia is the capital … of Bulgaria" at 8.48 and the Paris passage at
  −7.13, for "What is the capital of Bulgaria?". The same request failed on 3.124.0.
- After `docker kill` and `docker start`, `/v1/audio/speech` and `/v1/audio/transcriptions` both answered.
