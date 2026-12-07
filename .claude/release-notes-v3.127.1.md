# InferHub v3.127.1: two pictures asked with progress both arrive

A fix to v3.127.0 (phase 166), found while checking that release.

## What was wrong

In v3.127.0, `generate_image` asked with a progress token runs as an image job and then collected each picture from
`GET /api/images/jobs/{id}/content/{index}`. A job hands its pictures over once: the first read drops all of them. So a
call with `n` of 2 or more got the first picture, and the read of the second was refused with `410`. The tool answered
with that error instead of the pictures.

A call for one picture was not affected. A call with no progress token was not affected. Claude Code sends a token on
every call, so for it `generate_image` with `n` above 1 failed in v3.127.0 and worked in v3.126.0.

## What changed

- **`GET /api/images/jobs/{id}/content`** returns every picture of a job in one read, as JSON:
  `{"data":[{"index":0,"media_type":"image/png","projection":"…","b64_json":"…"}]}`. It follows the same read-once
  rule as `/content/{index}`, and refuses with the same `410` and `409`. It is on the coordinator and on a solo node.
- **`generate_image` with a progress token reads its pictures from that route**, in one read.
- The route is also the way for an HTTP client to collect a job with `n` above 1. Before, such a client could read only
  one of the job's pictures unless `Images:Jobs:KeepAfterRead` was on.

`GET /api/images/jobs/{id}/content/{index}` is unchanged. Zero new `PackageReference`.

Tests:
- `McpServicesTests` (Mesh), on a real hub with a node and on a real solo node: a call with a token and `n=2` returns
  the two pictures the route draws for the same request. It failed before the fix.
- `McpProtocolTests` (Shared): the picture's job path ends with the one read of `/content`.
- Full suite: 3183 passed, 83 skipped.

## Published image check

The coordinator's and the node's `/app` were taken from GHCR's `inferhub-coordinator:3.127.1` and `inferhub-node:3.127.1`
through the registry API (revision `6e4f444` on both) and run natively on this Windows box: a coordinator, a meshed node
and a solo node, with the picture tool backed by the test worker at 400 ms a step. This is also the published check of
phase 166.

- On both hosts, a picture with a token arrived as a stream: `queued`, steps up to `step 30 of 30`, then the picture.
  A call with no token was answered as `application/json`.
- On both hosts, a call with a token and `n=2` returned two pictures.
- On both hosts, a cancel sent at step 6 ended the call with `-32800`, and the job's state was `cancelled`.
- The published node's own `mcp-stdio`, pointed at the solo node, answered `initialize` with `inferhub-node 3.127.1`. It
  passed the progress lines on over 12 s as they came, returned two pictures for `n=2`, and wrote no answer for a
  cancelled call, whose job ended `cancelled`.

The images themselves were not run in Docker. A real diffusion model was not run.
