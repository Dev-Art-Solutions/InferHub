# InferHub v3.134.0: a batch runs on a node of its own

Phase 173. A node in solo mode now answers OpenAI's Batch API itself: `/v1/files` and `/v1/batches`, the same
calls the coordinator has answered since v3.122. The OpenAI SDK script that runs a file of prompts against a hub runs
unchanged against a laptop with no hub at all.

## Upgrading

Nothing to change. On a coordinator nothing a caller sees has changed. On a solo node (`LocalApi:Enabled=true`)
the new routes are on by default, behind the node's existing API keys; `Batches:Enabled=false` turns them off.

## What changed

**On a solo node:**

```python
client = OpenAI(base_url="http://localhost:5081/v1", api_key="your-local-key")
f = client.files.create(file=open("prompts.jsonl", "rb"), purpose="batch")
b = client.batches.create(input_file_id=f.id, endpoint="/v1/chat/completions", completion_window="24h")
b = client.batches.retrieve(b.id)                       # status, request_counts
client.files.content(b.output_file_id).text             # one answer per line, in the input's order
```

- **The same code as the coordinator's.** The batch book (files, batches, validation, the window, the cancel, the
  output and error files, persistence) moved into the shared library, and both hosts run it. The objects, statuses,
  errors, caps and `Batches:` keys are the coordinator's, with the same defaults.
- **Lines run on the node's own engine**, `Batches:Parallel` (4) at a time: `/v1/chat/completions`,
  `/v1/completions` and `/v1/embeddings`, answered as the node's own routes answer them, model aliases included.
- **A busy node is waited out.** When `Node:MaxConcurrency` or the node's resource cap is full, a line waits for the
  `Retry-After` and tries again until the batch's window ends. It is never written as a failure.
- **`Batches:Persistence=file`** keeps a batch's record, its answers as they arrive and its output files under
  `Batches:DataDirectory` (the node images: `/data/batches`). Never the input file: a batch a restart caught ends
  `failed` with `hub_restarted`, its answers in the output file and every unanswered line in the error file.
- **One owner.** Every file and batch on the box belongs to the same caller. `GET /v1/batches` lists them all; there
  is no `/api/admin/batches` on a node. No priority classes, organisations or providers there either.
  `Batches:Persistence=postgres` fails the node's startup, as it is a coordinator cluster's only.

**On the coordinator** nothing a caller sees changed. The batch code now sends each line through a delegate, and the
batch and file objects are rendered by one shared class for both hosts.

## Checked live

From source: a solo node over its own CPU-only Ollama (`qwen2.5:0.5b`, `all-minilm:22m`), one slot
(`Node:MaxConcurrency=1`), `Batches:Parallel=2`, `Batches:Persistence=file`, with the official OpenAI Python SDK
(3.68):

- Six sums and one line naming a model the node does not have: `completed` in 11.6 s, six answers (`2`, `4`, `6`,
  `8`, …) in the output file in order, the unknown model a `404` in the error file. With one slot and two lines in
  flight, no line failed for want of a slot.
- Five embeddings: `completed`, 384 dimensions each.
- A file whose lines name the wrong endpoint: the batch was created `failed` with `mismatched_endpoint` on line 1.
- Six long stories, cancelled after four seconds: `cancelled`, the two lines in the engine stopped, all six in the
  error file.
- **The node killed mid-batch** (process killed after two of six answers): the next start ended the batch `failed`
  with `hub_restarted` — "the node restarted while this batch ran: 3 of 6 requests were answered" — three answers in
  the output file, three `hub_restarted` lines in the error file. The prompt text appears in no file on the disk.
- A graceful stop is covered by a test over the real composition root: the line in the engine is left unanswered and
  the next process ends it `hub_restarted`.

**The published image.** `ghcr.io/dev-art-solutions/inferhub-node:3.134.0` (revision `45d721f`, with
`Batches__DataDirectory=/data/batches` set in the image) ran as a container in solo mode over the same CPU-only
Ollama, the batch directory mounted from the host. The same SDK check passed: chat with the unknown model's `404` in
the error file, embeddings, the bad file, the cancel. Then a six-line batch was stopped gracefully (`docker stop`)
after two answers: the node logged the batch as left for the restart, and after `docker start` it read `failed`,
`hub_restarted`, "2 of 6 requests were answered", two lines in the output file and four `hub_restarted` lines in the
error file. No prompt text was in the mounted directory.

Tests: 3 438 passed, 83 skipped (Shared, Coordinator, Node, Mesh, Desktop). The coordinator's batch tests ran unchanged in meaning, the Postgres archive tests too (against
a throwaway `postgres:16`, 12 passed).

## Not established

- **Only Ollama behind the node.** A node over llama.cpp, an OpenAI-compatible upstream or a cloud provider runs the
  same executor path, but no batch was run against one.
- **Only small batches.** The caps (`MaxRequestsPerBatch`, `MaxStoredBytes`) are the coordinator's and are covered
  by its tests; no 10 000-line file was run on a node.
- **InferHub Desktop** shows no batches. Whether its node serves them depends on its local API being on; not tried.
