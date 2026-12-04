# InferHub v3.123.1: a graceful stop ends a batch the way a crash does

A fix to v3.123.0's batch persistence, found by the check on the published image.

## What was wrong

On a **graceful** stop — `docker restart`, `docker stop`, a service stop — the coordinator closes its node connections before
it exits. In 3.123.0 a running batch kept starting lines in that moment; each came back at once `404 model_not_found` (or `502`)
and was kept as that line's answer. On the published image, `docker restart` in the middle of a 150-line batch left 70 lines
recorded as "model not found" instead of `hub_restarted`, so a caller resubmitting the `hub_restarted` lines, as documented,
would have missed them. Had the stop taken longer, every line would have been burned that way and the batch kept as `completed`.
A hard kill (the case the 3.123.0 live check used) was not affected.

## What changed

- When the hub begins to stop (`ApplicationStopping`, before the server closes node connections) a batch starts no other line,
  the lines in flight are let go, a non-200 that still comes back is not kept, and a batch with lines left is not ended. The
  next start ends it `failed`/`hub_restarted` exactly as after a crash. A 200 that arrives meanwhile is kept.
- Nothing changes with `Batches:Persistence=none`.

## Checked

- New test `AHubThatStopsGracefullyNeitherBurnsTheLinesLeftNorEndsTheBatch`: red with the change taken out (four lines sent,
  batch ended), green with it.
- The 3.123.0 image with this build's `/app` layered on it, a volume at `/data`, a node from source and the official OpenAI
  Python SDK: `docker restart` in the middle of a 150-line batch → `failed`/`hub_restarted`, 6 answers in the output file and all
  144 others `hub_restarted`; the finished batch byte-identical; the log says "left for the restart"; no prompt on the volume.
- Coordinator tests: 1197 passed, 59 skipped.

## Not established

As in 3.123.0: two live coordinators over Postgres, a full disk, very large batches.

## Checked on the published image

`ghcr.io/dev-art-solutions/inferhub-coordinator:3.123.1` (revision `4dc5be3`) in Docker with an API key, a volume at `/data` and
`Batches:Persistence=file`, a node from source on the host's Ollama, the same SDK script: `docker restart` in the middle of a
150-line batch → `failed`/`hub_restarted`, 8 answers in the output file and all 142 others `hub_restarted`, unchanged a few seconds
later; the finished 3-line batch byte-identical, its input `NotFound`; neither a prompt nor a `messages` field anywhere under
`/data/batches`. Container, volume and image removed afterwards.
