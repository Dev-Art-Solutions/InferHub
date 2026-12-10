# InferHub v3.131.0: the fleet answers Google's Gemini API

Phase 170. A client could speak four dialects to a coordinator: Ollama's, OpenAI's two and Anthropic's. Google's
Gemini API got a `404`. The `google-genai` SDKs, the Gemini CLI and anything built on them now get an answer from
your own nodes.

## Upgrading

Nothing to change, and no new configuration key. The new routes are guarded by the client keys you already have.

## What changed

**Google's Gemini API on the coordinator and on a solo node**, under both path versions: `/v1beta/models/…`, which
the Gemini CLI calls, and `/v1/models/…`, which `google-genai` 3.x calls.

- `:generateContent`, and `:streamGenerateContent`: server-sent events with `?alt=sse`, which every SDK sends, and
  one JSON array without it.
- `:embedContent` and `:batchEmbedContents`, through the same admission as `/v1/embeddings`.
- `GET /v1beta/models` and `GET /v1beta/models/{model}`: the fleet's models with the methods each one answers.
  `GET /v1/models` answers in this shape when the request carries `x-goog-api-key`, and in OpenAI's otherwise.

The request is translated at the edge into the chat the mesh already carries, so it is admitted, routed, queued,
failed over and metered exactly as a chat is: the client's `AllowedModels`, rate limits and daily budget, priority,
cloud providers, `X-InferHub-Retrieve` and `X-InferHub-Conversation` all apply. Nodes do not change.

- **`contents`** with `user` and `model` turns: text, pictures as `inlineData`, `functionCall` and
  `functionResponse`. **`systemInstruction`**. A field is read in either spelling, `mimeType` or `mime_type`, as
  Google's own endpoint reads it.
- **`generationConfig`**: `temperature`, `topP`, `topK`, `seed`, `maxOutputTokens` (an answer cut by it ends in
  `MAX_TOKENS`), `stopSequences`, the penalties, and structured output: `responseSchema` (OpenAPI's
  `"type": "OBJECT"` is converted), `responseJsonSchema`, or `responseMimeType: "application/json"`.
- **Functions**: `functionDeclarations`, and `functionCallingConfig` `AUTO`, `ANY` (with `allowedFunctionNames`) and
  `NONE`. The SDK's automatic function calling works.
- **Thinking**: with `includeThoughts`, a model's reasoning comes back as parts with `thought: true`.

**The key goes in `x-goog-api-key`** or `Authorization: Bearer`. A key in the URL (`?key=`) is not read, because it
would land in every proxy's access log, and the `401` says where to put it instead.

**Hosted tools are withheld, and the response says which.** `googleSearch`, `codeExecution`, `urlContext` and the
rest run at Google. A request that offers one is answered without it, and the `X-InferHub-Tools-Withheld` header
names it.

**Refused by name**, in Google's error envelope (numeric `code`, canonical `status`):

- `:countTokens` → `501`. There is no tokenizer here; the counts are in every answer's `usageMetadata`.
- `cachedContent` and `fileData` parts → `400`. Nothing is kept; send pictures inline.
- `candidateCount` above 1, audio or image `responseModalities`, `responseLogprobs`, and `outputDimensionality` on
  an embedding → `400`.

**In an active-active cluster** a member passes a Gemini request on by the model in its path. A new test caught that
this failed at first: the member did not keep the request body it had not read, so passing the request on threw and
it was served locally with a `404`. Fixed before the release.

The requests count in a new counter, `inferhub_gemini_requests_total`.

## Checked live

From source, a coordinator with one meshed node and a separate solo node, both on Ollama 0.40.18, with the official
`google-genai` Python SDK 3.9.0 as the client: 25 of 25 checks on each.

- Text with a system instruction, a conversation with model turns, an SSE stream, the JSON-array stream,
  `MAX_TOKENS`, a `responseSchema` answer, on `qwen2.5:0.5b`.
- A function call, its response sent back and used, and the SDK's automatic function calling with a Python function.
- `embedContent` and `batchEmbedContents` on `nomic-embed-text`; a picture to `llava`.
- Thought parts, blocking and streamed, on `inkling-2-mini`.
- The refusals: `countTokens`, an unknown model, `cachedContent`, `candidateCount`, a wrong key; `googleSearch`
  withheld and named. On the coordinator, a client limited to another model got `404 NOT_FOUND` for a chat and for an
  embedding, and a client at its rate limit got `429 RESOURCE_EXHAUSTED` with `Retry-After`.

**Gemini CLI 0.73.0** against the coordinator, with `GOOGLE_GEMINI_BASE_URL` and an API key: it answered a prompt,
and in a second run called its `read_file` tool on a real file through the hub and quoted the file back. It used only
`/v1beta/…:streamGenerateContent` and never asked for `countTokens`.

**Found live:** `google-genai` 3.9.0 calls `/v1`, not `/v1beta`, and sends `inline_data.mime_type` in snake case.
The first build served only `/v1beta` and read only camel case; both are fixed in this release.

Tests: 3 377 passed, 83 skipped.

## Not established

- **Vertex AI's paths** (`projects/…/locations/…/publishers/google/models/…`) are not served, and Vertex clients were
  not tried.
- **The Gemini CLI running a command that needs approval.** Only a read-only tool was run; the CLI was not run in
  `--yolo` mode.
- **`thoughtsTokenCount` is not reported.** Ollama's `eval_count` includes the thinking and does not split it out.
- **On a solo node an unknown model is a `502`**, as in its other dialects; on a coordinator it is a `404`.
- Only the Python SDK and the Gemini CLI were used. The JS SDK, backends other than Ollama, and a cloud provider
  answering a Gemini request were not run live. An active-active cluster was covered by tests, not run live.

## Checked on the published images

`ghcr.io/dev-art-solutions/inferhub-coordinator:3.131.0` and `inferhub-node:3.131.0`, both labelled with revision
`a01508e`, the tag's commit. Their `/app` was pulled from the registry and run natively: the binaries, not the
containers, so the images' OS layers were not exercised. A coordinator with one meshed node and a solo node on the
same Ollama, with `google-genai` 3.9.0 and the check script with its thinking check on: 26 of 26 on each. The
Gemini CLI 0.73.0 ran its `read_file` tool through the published coordinator and quoted the file back.
