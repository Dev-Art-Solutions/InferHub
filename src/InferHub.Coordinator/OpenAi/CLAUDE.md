# InferHub.Coordinator/OpenAi — agent context

**Scope: `src/InferHub.Coordinator/OpenAi/`**, and the files that answer OpenAI's Responses API on both hosts:
`src/InferHub.Shared/OpenAi/ResponsesDialect.cs` (`ResponsesTranslator`, `ResponsesStream`), `ResponsesEndpoints.cs` here, and
the node's `LocalApi/LocalResponsesEndpoints.cs`. Since phase 170 also Google's Gemini API, answered the same way:
`src/InferHub.Shared/Gemini/GenerateContentDialect.cs`, `Endpoints/GeminiEndpoints.cs`, `LocalApi/LocalGeminiEndpoints.cs`.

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

### Phase 170 (Google's Gemini API, answered) — load-bearing; a fifth client-facing surface, shaped after 168 and 169

Here rather than in `src/InferHub.Coordinator/CLAUDE.md` (at 1088) because it is 169's shape in another vendor's grammar. The
files: `src/InferHub.Shared/Gemini/GenerateContentDialect.cs` (`GenerateContentTranslator`, `GenerateContentStream`,
`GoogleErrors`), `src/InferHub.Coordinator/Endpoints/GeminiEndpoints.cs`, the node's `LocalApi/LocalGeminiEndpoints.cs`.

**D1 — Two path versions, one translation, the model read from the path, and every field read by either spelling.** The
Gemini CLI calls `/v1beta/models/{model}:{method}`; **google-genai 3.x calls `/v1`** (its `api_version` default changed) — found
live as a 405, because only `GET /v1/models/{id}` existed there. The POST methods under `/v1/models/` belong to this dialect
alone; the two GETs are OpenAI's and answer Google's shape when the request carries `x-goog-api-key`, as 168 did on
`anthropic-version`. Ollama names carry colons (`qwen2.5:0.5b`), so the method is what follows the *last* colon, and only when
it is one of the five; otherwise the colon is part of the name. Google's endpoint parses proto3 JSON, which takes `mimeType`
and `mime_type` alike, and google-genai sends `inline_data.mime_type` inside a part it otherwise camel-cases — a picture the SDK
sent correctly was refused until `Has` read both. Admission, routing, failover, retrieval headers and metering are a chat's
(rule 6, 21 D3). **`/v1beta` is a sibling of `/v1`, not under it** (`StartsWithSegments` compares segments), so the bearer
guard, the audit, the organisation scope, the standby's refusal set and the solo guard each list it; `OpenAiAuthTests` holds
the four that a missing prefix would have opened. The member-forwarding middleware reads the model from the path and buffers
the body it does not read — without that, a forward threw on the rewind and every Gemini request for a model another member
holds was served here and answered 404 (`ClusterForwardingTests`). Counted in `inferhub_gemini_requests_total`.
**Rejected: `/v1beta` only** — the current SDK would never reach it.

**D2 — The key comes from `x-goog-api-key`, beside `Authorization: Bearer` and `x-api-key`, and never from `?key=`.** The same
key from a third header opens exactly what the Bearer token opens. A key in a URL is a key in every proxy's access log and in
any trail that keeps a query; the 401 says where to send it instead. **Rejected: reading `?key=`** — Google's REST examples
use it, and a key a client was told to put in a URL is one it puts there everywhere.

**D3 — A stream is whole `GenerateContentResponse` pieces: SSE with `alt=sse`, one JSON array without it; a failure is an error
piece.** That is what Google's endpoint does with each, and every SDK asks for `alt=sse`. Only the last piece has
`finishReason` and `usageMetadata` (Ollama reports counts on its last chunk). A call goes out whole, in one piece (27). After the
first byte a failure is a piece of Google's envelope — the SDKs raise on a piece that begins `{"error":` — and closes the array
in the array framing: an answer cut short must not read as one that finished (168 D4). An answer with nothing in it carries an
empty text part, as Google's do.

**D4 — Thinking is a `thought: true` part when `thinkingConfig.includeThoughts` asks, and the budget switches nothing.** 169
D4's reasoning: Ollama's `think` is never sent (a model that cannot think answers 400 to it), and a thought part in the *input*
is read past. `thoughtsTokenCount` is not reported — `eval_count` holds the thinking and does not split it out.

**D5 — OpenAPI schemas become JSON Schema, and hosted tools offered are withheld and named.** `parameters` and `responseSchema`
are OpenAPI's subset — `"type": "OBJECT"`, `nullable` — so types go lowercase, `nullable` becomes `null` in the type and
`propertyOrdering` is dropped; `parametersJsonSchema` / `responseJsonSchema` cross as written. `googleSearch`, `codeExecution`,
`urlContext` and the rest run at Google: offered, the model is not shown them and `X-InferHub-Tools-Withheld` names them (169
D6). An unknown tool kind is a 400. `functionCallingConfig`: `NONE` shows no functions, `ANY` requires a call — of the one
function when `allowedFunctionNames` names one. A call's `id` goes out only when the backend gave one; a `functionResponse`'s
`response` object reaches the model as written.

**D6 — Refusals are Google's envelope, numeric `code` and canonical `status`, and what needs a kept thing is refused by name.**
64 D9's shape, the other way round. `cachedContent` and a `fileData` part carry `NothingKept` (rule 7, 29 D2); `countTokens` is
a 501 (168's reason); `candidateCount` above 1, output modalities other than text and `responseLogprobs` are 400s; a
`responseMimeType` other than text and JSON is a 400 (`text/x.enum` would answer a quoted string). `safetySettings` is read
past: no filter runs here, so there is nothing to set. On a solo node an unknown model is the engine's failure, a 502, as in
its other dialects (168's note).

**D7 — Embeddings go through 167's door, one Ollama embed for a whole batch.** `:embedContent` is one text (its parts joined),
`:batchEmbedContents` every request's text in one embed — each request must name the path's model. `outputDimensionality` is a
400: a vector cut short is only right for a model trained for it. `taskType` and `title` are read past.

**D8 — The model list is `/v1/models`' catalogue, with the methods the fleet declares for each name.** `chat` gives
`generateContent` and `streamGenerateContent`, `embed` the two embed methods; a name the fleet declares nothing for (an older
node) reads as a language model; a name with neither (a picture model) is left out. One page: no `nextPageToken`.

> **Established live**, with `google-genai` 3.9.0 against a hub with a real node and a solo node over Ollama (25/25 each, rig
> and `check.py` in `C:/tmp/p170`): text, history, SSE and array streams, `MAX_TOKENS`, a schema, a function round trip and
> automatic function calling, both embed methods, a picture to `llava`, thought parts from `inkling-2-mini`, the refusals, a
> wrong key. **The Gemini CLI 0.73.0** answered through a hub (`GOOGLE_GEMINI_BASE_URL`, auth `gemini-api-key`) and ran its
> `read_file` tool on a real file; it calls only `/v1beta/…:streamGenerateContent`, never `countTokens`.
> **Not established:** Vertex AI's paths (`projects/…/locations/…`), which this does not serve.
