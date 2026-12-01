# v3.120.0 — social copy

Blog: https://blog.devart.solutions/blog/inferhub-3-120-text-jobs-on-a-node-with-no-coordinator

## Facebook

InferHub 3.120: a single machine running InferHub on its own can now take long answers as jobs. Submit, get an id at once, come back for the answer. Until now only the coordinator could do that.

It is the coordinator's own code, shared: OpenAI's shape under /v1/jobs, retries made safe with an Idempotency-Key, and finished answers kept across a restart without ever writing the prompt to disk. A busy node makes the next job wait instead of refusing it.

https://blog.devart.solutions/blog/inferhub-3-120-text-jobs-on-a-node-with-no-coordinator

## X

InferHub 3.120: one machine, no coordinator, and long answers as jobs — submit, get an id, read the answer later. Same code as the coordinator: /v1/jobs, Idempotency-Key, answers kept across a restart.

https://blog.devart.solutions/blog/inferhub-3-120-text-jobs-on-a-node-with-no-coordinator
