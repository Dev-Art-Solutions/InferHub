# InferHub v3.130.0: the fleet answers OpenAI's Responses API

Phase 169. A client could speak three dialects to a coordinator: Ollama's, OpenAI's Chat Completions and, since
v3.129, Anthropic's Messages API. OpenAI's newer API, `POST /v1/responses`, got a `404`. The OpenAI SDKs'
`responses.create`, Codex CLI and agent frameworks built on the Responses API now get an answer from your own nodes.

## Upgrading

Nothing to change, and no new configuration key. `/v1/responses` is guarded by the client keys you already have.

## What changed

**`POST /v1/responses` on the coordinator and on a solo node.** The request is translated at the edge into the chat
the mesh already carries, so it is admitted, routed, queued, failed over and metered exactly as a chat is: the
client's `AllowedModels`, rate limits and daily budget, priority, cloud providers, `X-InferHub-Retrieve` and
`X-InferHub-Conversation` all apply. Nodes do not change.

- **Input** as a string or as items: messages with text and base64 images, `function_call` and
  `function_call_output`. **`instructions`**, **`max_output_tokens`**, `temperature`, `top_p`.
- **Streams** are the API's typed events, each with its `sequence_number`: `response.created`,
  `response.in_progress`, the output items with their deltas, then `response.completed`. An answer cut by
  `max_output_tokens` ends in `response.incomplete` (blocking: `status: "incomplete"`, reason
  `max_output_tokens`). A failure after the first byte ends in `response.failed`.
- **Tools**: `function` tools and `namespace` tools. A namespace's functions are shown to the model by their own
  names, and a call to one comes back with its `namespace`, as the API defines. Codex sends one on every request.
- **Thinking**: a model's reasoning comes back as a `reasoning` item of `reasoning_text`. `reasoning.effort` does not
  switch it on or off.
- **Structured output**: `text.format` with a JSON schema, or `json_object`.

**Nothing is kept.** Every response says `store: false`. `previous_response_id`, `conversation` and `item_reference`
are a `400` that says to send the conversation as input items. `GET` and `DELETE /v1/responses/{id}`, its
`input_items` and `cancel` are a `404` with the same sentence. `background: true` is a `400` naming `/v1/jobs`.

**Hosted tools are withheld, and the response says which.** Web search, file search, code interpreter, image
generation, remote MCP and tool search run at OpenAI. A request that offers one is answered without it, and the
`X-InferHub-Tools-Withheld` header names it. A request whose `tool_choice` demands one is a `400`. Tools the client
runs in its own grammar (`custom`, `local_shell`, `shell`, `apply_patch`, computer use) are a `400`.

**Refused by name:** `POST /v1/responses/input_tokens` → `501`. There is no tokenizer here for the models a fleet
serves; the real counts are in the `usage` of every response.

Errors are in OpenAI's envelope, the one `/v1/chat/completions` already uses. The requests count in
`inferhub_openai_requests_total`.

## Checked live

From source, a coordinator with one meshed node and a separate solo node, both on Ollama 0.40.18, with the official
OpenAI Python SDK 3.66.0 as the client: 22 of 22 checks on the coordinator, and 21 of 21 on the solo node in one of two runs (the other is below).

- Text, `instructions`, a conversation re-sent as items, a stream with its events in order and its sequence numbers,
  `max_output_tokens` ending in `incomplete`, a JSON schema answer, on `qwen2.5:0.5b`.
- A function call, its output sent back and used, a streamed function call.
- A `reasoning` item, blocking and streamed, on `inkling-2-mini`.
- The refusals: `previous_response_id`, a retrieve by id (`404`), an unknown model, a demanded hosted tool, and an
  offered one withheld and named in the header.

**Codex CLI 0.175.0** against the coordinator, with `wire_api = "responses"`: it answered a prompt, and in a second
run made shell calls over several turns through the hub.

Tests: 3 307 passed, 83 skipped.

## Not established

- **Codex running a command.** Its own Windows sandbox refused `powershell.exe` under `read-only` and
  `workspace-write`, so what went through the hub was the call, the refusal Codex sent back as
  `function_call_output`, and the model's next turn. Codex was not run with its sandbox off.
- **`tool_choice: "required"` is not enforced.** It is passed to the engine, and Ollama ignores it. On the solo node
  `qwen2.5:0.5b` answered in text in one run where a call was required.
- **`reasoning_tokens` is 0.** Ollama's `eval_count` includes the thinking and does not split it out.
- **On a solo node an unknown model is a `502`**, as in its other dialects; on a coordinator it is a `404`.
- Only the Python SDK and Codex were used. Backends other than Ollama, and a cloud provider answering a
  `/v1/responses` request, were not run live.

## Checked on the published images

`ghcr.io/dev-art-solutions/inferhub-coordinator:3.130.0` and `inferhub-node:3.130.0`, both labelled with revision
`ce094a0`, the tag's commit. Their `/app` was pulled from the registry and run natively: the binaries, not the
containers, so the images' OS layers were not exercised. A coordinator with one meshed node and a solo node on the
same Ollama, with the OpenAI SDK and the check script grown to 25 checks: the solo node 25 of 25; the coordinator 24
of 25 on its first run and 25 of 25 on the three after. The first run's failure was not captured, so which check it
was is not known.
