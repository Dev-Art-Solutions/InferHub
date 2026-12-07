# InferHub v3.127.0: a long MCP tool call says how far it is, and a cancel stops it

Phase 166. Since v3.126 an assistant can ask `/mcp` for a picture. The call answered nothing until the picture existed, so
the person saw no sign of work and a client with a tool timeout could give up on a slow card. When the person stopped the
assistant, the `notifications/cancelled` it sent was read as a notification and dropped, and the card kept rendering.
Through `mcp-stdio` the bridge forwarded the cancel and left the tool's request open.

## What changed

- **A `tools/call` that carries `_meta.progressToken` is answered as an SSE stream.** The stream carries
  `notifications/progress` while the tool runs, then the result as its last event. The client must also accept
  `text/event-stream`. A call with no token gets one JSON body, exactly as in v3.126.
- **`generate_image` reports the worker's own steps** (`step 12 of 30`). Asked with a token, it runs as an image job
  through `/api/images/jobs`, so it uses the same queue and metering as `/v1/images/generations`. It is not bound by
  `Images:SyncMaxWaitSeconds`.
- **A tool that measures nothing gets a heartbeat.** `chat`, `speak` and the others are told every `Mcp:ProgressSeconds`
  (10; `0` = off) that the call is still running, as whole seconds elapsed. On a node the key is
  `LocalApi:Mcp:ProgressSeconds`.
- **`notifications/cancelled` stops the call it names.** The route under the tool is cancelled as if its client had left,
  which already reaches the node. A picture's job ends `cancelled`. The call is answered with error `-32800`. Only the
  caller who made a call can cancel it.
- **`mcp-stdio` passes each event on as it arrives.** Before, it read the whole answer first, which would have delivered
  every progress line at the end. On a cancel it also ends the HTTP request of the call it names, and writes no answer
  for that call.
- All of this holds on a coordinator and on a solo node.

A deployment that changes no config behaves as v3.126.0 for a client that sends no progress token. A client that does
send one, as Claude Code does, now gets a stream. Zero new `PackageReference`; `InferHub.Shared.csproj` is still empty.

## Checked live

A coordinator, a meshed node and a solo node were built from source on this Windows box. The picture tool was backed by
the repository's test worker at 400 ms a step, not by a diffusion model.

- **On both hosts:**
  - A picture with a token arrived as `queued`, then steps up to 30 as separate events, then the picture.
  - A cancel sent at step 6 ended the call with `-32800`, and the job's state was `cancelled`.
  - A call with no token was answered as `application/json`.
- **Heartbeat:** a long `chat` on the coordinator, with `Mcp:ProgressSeconds=2`, got a progress event every 2 s and then
  its answer.
- **Claude Code** sends a progress token on its own. The coordinator's log shows its `generate_image` call answered as
  `text/event-stream` over 12.7 s, and it reported the picture. The same call through `mcp-stdio` to the solo node also
  returned the picture.
- **Cancel through the bridge:** progress lines came out one by one, the cancel produced no answer for the call, and the
  job's state was `cancelled`.

The live check found one bug, fixed in this release: `chat` asked with a token failed with "Headers are read-only",
because the tool set a response header after the stream had started.

Tests:
- `McpServicesTests` (Mesh), on a real hub with a node and on a real solo node: a slow picture reports growing steps
  and is the route's picture; a cancel ends the call and the job is `cancelled`.
- `McpProtocolTests` (Shared): progress with and without a token, the heartbeat, a cancel bound to its caller, the
  picture's job path and its delete on cancel, and the bridge's streaming and cancel.
- `UsersAndMcpTests` (Coordinator): `chat` asked with a token ends with its result.
- Full suite: 3182 passed, 83 skipped.

## Not established

- **A real diffusion model.** Steps and cancel were checked with the test worker only.
- **What claude.ai, ChatGPT and the OpenAI Responses API do with progress.** They need a public https URL, and this
  check had none.
- **Whether a client resets its tool timeout on a progress event.** That is the client's choice. Claude Code received
  the stream; its timeout was not tested.
- **`create_video` and `get_video`** still work by asking again; they report no progress of their own.
- **In a cluster**, a cancel must reach the coordinator that is running the call.

## Known issue, fixed in v3.127.1

`generate_image` asked with a progress token and `n` of 2 or more answers with an error instead of the pictures. One
picture, and any call without a token, are not affected. Use v3.127.1.
