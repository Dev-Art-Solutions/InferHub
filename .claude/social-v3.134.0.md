# v3.134.0 — social copy

Blog: https://blog.devart.solutions/blog/inferhub-3-134-batches-on-a-single-machine

## Facebook

InferHub 3.134: OpenAI's Batch API now works on a single machine, with no coordinator.

Upload a file of prompts with the usual OpenAI library, go to sleep, and read a file of answers in the morning. A busy machine is waited for, not counted as a failure. If the machine restarts halfway, you get the answers it had and a list of what to send again. Your prompts are never written to disk.

https://blog.devart.solutions/blog/inferhub-3-134-batches-on-a-single-machine

## X

InferHub 3.134: OpenAI's Batch API on a single machine, no coordinator needed. Upload a file of prompts, read a file of answers later; a restart keeps the answers, never the prompts.

https://blog.devart.solutions/blog/inferhub-3-134-batches-on-a-single-machine
