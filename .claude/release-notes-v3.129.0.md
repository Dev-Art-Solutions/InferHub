# InferHub v3.129.0: the fleet answers Anthropic's Messages API

Phase 168. A client could speak two dialects to a coordinator: Ollama's and OpenAI's. Since v3.31 the fleet can *ask*
Anthropic, but a client that *speaks* Anthropic's Messages API — the Anthropic SDKs, Claude Code, an agent framework
with an Anthropic provider — got a `404` from `/v1/messages`. Now it gets an answer from your own nodes.

## Upgrading

Nothing to change, and no new configuration key. `/v1/messages` is guarded by the client keys you already have.

**One answer changes for existing clients, on a node that runs Ollama:** an answer cut by its token limit now says so —
`finish_reason: "length"` on `/v1/chat/completions`, `done_reason: "length"` on `/api/chat`. Until v3.128 it said `stop`.
A client that retries or continues on `length` starts doing it.

## What changed

**`POST /v1/messages` on the coordinator and on a solo node.** The request is translated at the edge into the chat the
mesh already carries, so it is admitted, routed, queued, failed over and metered exactly as a chat is: the client's
`AllowedModels`, rate limits and daily budget, priority, cloud providers, `X-InferHub-Retrieve` and
`X-InferHub-Conversation` all apply. Nodes do not change and do not learn that the dialect exists.

- **Text**, blocking and streamed. A stream is Anthropic's named events (`message_start`, `content_block_start` /
  `_delta` / `_stop`, `message_delta`, `message_stop`), with the token counts in `message_delta`.
- **`system`** as a string or as blocks. **`max_tokens`** is required, as on the real API, and limits the answer;
  `temperature`, `top_p`, `top_k`, `stop_sequences`.
- **Tools**: `tools` with an `input_schema`, `tool_use` in the answer, `tool_result` in the next request. In a stream a
  call arrives whole, as one `tool_use` block and one `input_json_delta`.
- **Images** as base64.
- **Thinking**: with `thinking: {"type":"enabled"}` or `"adaptive"` a model's reasoning comes back as `thinking`
  blocks; without it the reasoning is dropped. The field never switches a model's thinking on.
- **Structured output**: `output_config.format` (or `output_format`) with a JSON schema.

**The key goes in `x-api-key` or in `Authorization: Bearer`.** It is the same client key in a second header, accepted
on every client route. An admin key still cannot run inference.

**Refusals are in Anthropic's envelope**, `{"type":"error","error":{"type":…,"message":…}}`, with the type its SDKs
choose their exception by: `invalid_request_error` (400), `authentication_error` (401), `billing_error` (402),
`permission_error` (403), `not_found_error` (404), `rate_limit_error` (429, with `Retry-After`), `overloaded_error`
(503), `timeout_error` (504), `api_error` otherwise. A stream that fails after its first byte ends in an `error` event.

**`GET /v1/models` answers in Anthropic's shape** when the request carries `anthropic-version`, and in OpenAI's
otherwise.

**Refused by name:**

- `POST /v1/messages/count_tokens` → `501`. There is no tokenizer here for the models a fleet serves, and an estimate
  is a number a client budgets its context against. The real counts are in the `usage` of every answer.
- A server tool (web search, code execution) → `400`. Those run at Anthropic.
- An image by URL → `400`. The coordinator does not fetch a caller's URLs.

`cache_control`, `metadata`, `context_management` and `output_config.effort` are accepted and ignored.

**`inferhub_anthropic_requests_total`** on `/metrics`: the requests that arrived in this dialect, present at zero.

**OllamaClient 2.0.1 → 2.2.0 on the node.** The node reads Ollama's answer into that package's types and writes it out
again, and 2.0.1's types had no `done_reason`, no `thinking` and no tool-call ids. That is the change under
*Upgrading*; it was found by asking for `max_tokens` through a real node. No new package.

## Checked live

From source, a coordinator with one meshed node and a separate solo node, both on Ollama 0.40.18, with the official
Anthropic Python SDK 2.18.0 as the client. 37 of 37 checks: 20 on the coordinator, 17 on the solo node.

- A message, a system prompt, `max_tokens` cutting an answer (`stop_reason: max_tokens`), a stream with its events in
  order and its counts, on `qwen2.5:0.5b`.
- A tool call, the tool's result sent back and used, and a streamed tool call with its `input` parsed by the SDK.
- A picture described, and a `thinking` block when asked for and none when not, on `inkling-2-mini`.
- Each refusal raised as the SDK's own exception class: `NotFoundError`, `AuthenticationError`, `BadRequestError`,
  `RateLimitError` with `Retry-After`, and a model outside `AllowedModels` reading the same as one that does not exist.
- `Authorization: Bearer`, both shapes of `/v1/models`, the metric.

**Claude Code 2.1.105** against the coordinator, with `ANTHROPIC_BASE_URL` and `ANTHROPIC_AUTH_TOKEN`: it answered a
prompt (29 345 input tokens of its own system prompt and tools), and in a second run read a file with its Read tool
and answered from it, two turns.

Tests: 3 261 passed, 83 skipped. One mesh test, `ToolUploadTests.TheNodeEnforcesItsOwnCeiling…`, failed once in the
full run and passed alone; it does not touch this change.

## Not established

- **`tool_choice` is not enforced.** It is passed to the engine, and Ollama ignores it. `{"type":"none"}` works,
  because the tools are withheld.
- **Claude Code needs a model with the context for its own prompt.** One run on a 32k-context model failed its second
  turn with Ollama's "the prompt is longer than the context length"; the same run repeated succeeded. I did not find
  which of the two requests' sizes or the model's loaded context made the difference.
- **That error reaches the client as a `502 api_error`, not a `400`.** OllamaClient does not carry Ollama's status.
- **On a solo node an unknown model is a `502`**, as in its other two dialects: it has no registry to ask. On a
  coordinator it is a `404 not_found_error`.
- **Claude Code asks a small model for session titles** (`claude-haiku-…`). Those requests get a `404` and it carries
  on; `ANTHROPIC_DEFAULT_HAIKU_MODEL` names a model of yours instead. Not tried with it set.
- Only the Python SDK was used. The TypeScript SDK, and backends other than Ollama, were not run.
- A cloud provider answering a `/v1/messages` request was not run live.

## Checked on the published images

`ghcr.io/dev-art-solutions/inferhub-coordinator:3.129.0` and `inferhub-node:3.129.0`, both labelled with revision
`0e960e1`, the tag's commit. Their `/app` was pulled from the registry and run natively: the binaries, not the
containers, so the images' OS layers were not exercised. A coordinator with one meshed node and a solo node, the same
Ollama, the same 37 checks with the Anthropic SDK: 37 of 37.
