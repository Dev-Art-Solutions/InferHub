# InferHub v3.132.0: model aliases

Phase 171. Claude Code asks for a Claude model, the Gemini CLI for a Gemini model, and a fleet that has neither
answered `404`. You can now write which of your models answers a name, so those tools run with no model set.

## Upgrading

Nothing to change. Without a `Models:Aliases` section nothing is renamed. One answer changes on a **solo node**: a
model it does not have is now a `404`, as on a coordinator. It was a `502`.

## What changed

**`Models:Aliases`, on the coordinator and on a solo node:**

```json
"Models": {
  "Aliases": [
    { "Name": "smart",    "Models": [ "qwen3.8:latest", "llama3.1:8b" ] },
    { "Name": "claude-*", "Models": [ "qwen3.8:latest" ] }
  ]
}
```

- A name is exact, or ends in `*`. Exact wins over a pattern, a longer pattern over a shorter one. A name that really
  is a model is always that model.
- The first model in the list answers. The next is used only when nobody can serve the one before it; a busy model is
  waited for as always, and an answer that has begun is never moved.
- **An embedding uses the first model only.** Vectors from two models cannot be compared.
- The answer carries the name that was asked for, and the new `X-InferHub-Model` header says which model gave it.
- **Limits and usage are the real model's.** `AllowedModels` names models: an alias whose models are all outside a
  client's list is a `404` for that client.
- A cloud provider's model may be listed if that provider already maps it. Nothing goes to a cloud otherwise.
- It covers chat and completions in all five dialects, embeddings, text jobs, batches and the MCP tools.
- The file is read again when it changes. A section that is wrong stops the start and names the key; a wrong edit of
  a running coordinator keeps the last good table.

The console shows each alias and what answers it now, from `GET /api/admin/model-aliases`. Exact names appear in the
model lists.

## Codex needs a name of your own

For an OpenAI model name, Codex sends its tools in a grammar that Ollama has no field for, and the request is a `400`.
Codex works through an alias OpenAI does not have: `model = "smart"` in its `config.toml`.

## Checked live

From source, a coordinator with one node and a separate solo node, both on a real Ollama:

- An alias in each dialect, an embedding, a text job, the model list and an unknown name, on both; a batch, a limited
  client's refusal and the usage record on the coordinator. All passed.
- **Claude Code 2.1.105** and **Gemini CLI 0.73.0** with no model set each answered a prompt through the coordinator.
- **Codex 0.177.1** answered with `model = "smart"`, and failed as described above without it.

Tests: 3 413 passed, 83 skipped.

## Not established

- **The coding tools were asked for one short answer each**, not a long piece of work. How well they do depends on the
  model and its context: Claude Code's own prompt is about 30 000 tokens.
- The Gemini CLI also asks a model to classify each prompt. With the local model that step logged an error, and the
  CLI went on without it.
- An alias answered by a cloud provider, and by another member of a cluster, were covered by tests, not run live.
- Image, audio, video and rerank models, Brio, and a collection's embedding model are not aliased.

## Checked on the published images

`/app` of `inferhub-coordinator` and `inferhub-node` 3.132.0 (revision 1857746), run with a real Ollama: all 27 checks
passed on a coordinator with one node and on a solo node, and Codex answered with `model = "smart"`.
