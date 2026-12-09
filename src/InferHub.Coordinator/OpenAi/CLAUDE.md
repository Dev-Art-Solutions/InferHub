# InferHub.Coordinator/OpenAi — agent context

**Scope: `src/InferHub.Coordinator/OpenAi/`**, and the files that answer OpenAI's Responses API on both hosts:
`src/InferHub.Shared/OpenAi/ResponsesDialect.cs` (`ResponsesTranslator`, `ResponsesStream`), `ResponsesEndpoints.cs` here, and
the node's `LocalApi/LocalResponsesEndpoints.cs`.

> **Read the root `CLAUDE.md` first**, then `src/InferHub.Coordinator/CLAUDE.md`: the OpenAI edge itself — one dispatch path,
> two formatters (21 D2/D3) — and phase 168, the Anthropic dialect this one is shaped after, are recorded there.

## Related context

- The other direction, this fleet *asking* ChatGPT in the same API (103): `src/InferHub.Shared/ChatGpt/CLAUDE.md`
- The data-URL-only rule for images (29 D2): `src/InferHub.Shared/CLAUDE.md`
- The text-jobs door a `background` request is sent to (150, 157): `src/InferHub.Coordinator/Services/CLAUDE.md`

## Decisions recorded here

### Phase 169 (OpenAI's Responses API, answered) — load-bearing; a fourth client-facing surface, the OpenAI dialect's newer one

**D1 — `POST /v1/responses` is a translation at the edge, and nothing past it learns the dialect.** The body becomes the Ollama
chat `InferenceCore.DispatchAsync` already carries (rule 6, 21 D3): admission, routing, failover, the queue, providers, retrieval
headers and metering are a chat's, and the refusals are `OpenAiEndpoints.DispatchError`'s, reused rather than copied. The
translator is in `InferHub.Shared` because a solo node answers the same route with the same code (37 D2); `ResponsesParityTests`
compares the two over real Kestrel. It counts in `inferhub_openai_requests_total` — it is the OpenAI dialect, not a new one.
**Rejected: reusing `ChatGptResponsesClient`'s DTOs** — they are typed for the subset this hub *sends* ChatGPT; a client's request
is the whole API, and one set of names read two ways couples an upstream to an edge.

**D2 — Nothing is kept, so every response says `store: false`, and only what needs a kept response is refused.** The API's
default is `store: true` and an SDK sends nothing, so refusing that would refuse every plain `responses.create`; the response
states the truth instead. `previous_response_id`, `conversation`, an `item_reference` and a stored `prompt` are a 400 carrying
`ResponsesTranslator.NothingKept`; `GET`/`DELETE /v1/responses/{id}`, `…/input_items` and `…/cancel` are a 404 with the same
sentence. A caller re-sends the conversation as input items, which is what Codex (`store: false`) already does. `background: true`
is a 400 naming `/v1/jobs`. **Rejected: holding responses in memory for a few minutes** — a second place prompts and answers live
(rule 7), for the one feature the clients that matter do not use.

**D3 — A stream is the typed events, each with its `type` and a `sequence_number`; a call goes out whole; a failure is
`response.failed`.** `response.created`, `response.in_progress`, an item's `output_item.added` … `output_item.done` (a message's
`content_part` and `output_text` events, a call's `function_call_arguments` pair), then `response.completed` — or
`response.incomplete` when the token limit cut the answer, which the blocking answer reports as `status: incomplete` with
`incomplete_details.reason: max_output_tokens`. Ollama sends a call in one chunk (27), so one item and one arguments delta. A
failure after the first byte is `response.failed` with the error and the items that did finish: an answer cut short must not read
as one that finished (168 D4). No `[DONE]`; this API has none. An answer with neither text nor a call still carries an empty
message, on both paths, because an empty `output` reads as nothing produced.

**D4 — A model's thinking is a `reasoning` item of `reasoning_text`, and `reasoning.effort` switches nothing.** Raw reasoning from
a local model is what the API calls `reasoning_text` (as gpt-oss's is), not a summary, so `summary` is empty and the stream sends
`response.reasoning_text.delta`. It never sends Ollama's `think` (168 D5: a model that cannot think answers 400 to
`think: true`). A `reasoning` item in the *input* is read past: a local model cannot use encrypted content, and earlier thinking
is not something it said. `reasoning_tokens` is 0 — Ollama's `eval_count` holds the thinking and does not split it out.

**D5 — A `namespace` tool's functions are shown to the model by their own names, and a call to one answers with its
namespace.** Found by pointing Codex 0.175 at a hub: it sends `exec_command` beside a `multi_agent_v1` namespace of five
functions, and the API's `function_call` carries `namespace` for exactly this. Two functions the model would see under one name
are a 400 rather than a guess. **Rejected: refusing namespaces** — Codex sends one on every request, so it would not work at all.

**D6 — A hosted tool a request *offers* is withheld from the model and named in `X-InferHub-Tools-Withheld`; one it *demands*
is refused; a tool the client runs in its own grammar is refused.** Web search, file search, code interpreter, image generation,
remote MCP and tool search run at OpenAI. Codex offers `web_search` on every request, so 168 D6's flat refusal would have
refused Codex outright. Withheld, the model is told nothing false — 168 D6's actual argument is that a model told it has a tool
nobody runs answers worse — and the header says what this answer could not use. A `tool_choice` naming one is a 400: answering
without a tool the caller required is not honest. `custom`, `local_shell`, `shell`, `apply_patch` and computer use stay a 400 —
a client that offers one is counting on the model to use it, in a grammar Ollama has no field for.
**Rejected: withholding silently** — the caller could not tell a web-search answer from one without it.

> **Not established live:** Codex running a shell command — its own Windows sandbox refused `powershell.exe` ("blocked by
> policy") under both `read-only` and `workspace-write`, so what ran through the hub was the call, the refusal Codex sent back as
> `function_call_output`, and the model's next turn. `tool_choice: required` is passed on and Ollama does not enforce it (168 D7);
> `qwen2.5:0.5b` sometimes answers in text instead.
