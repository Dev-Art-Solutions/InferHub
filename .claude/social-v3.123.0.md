# v3.123.0 — social copy

Blog: https://blog.devart.solutions/blog/inferhub-3-123-a-batch-outlives-its-hub

## Facebook

InferHub 3.123 lets a batch outlive a coordinator restart. With one setting, the coordinator keeps each batch and every answer as it arrives, but never the requests themselves.

A batch caught mid-run comes back as failed because of the restart. The answers it already had are in the output file, and the unanswered requests are listed so you send only those again. Nothing is sent twice. Batches now also show up in the console and in monitoring.

https://blog.devart.solutions/blog/inferhub-3-123-a-batch-outlives-its-hub

## X

InferHub 3.123: a batch survives a coordinator restart. The answers it had are kept, the requests never are, and the unanswered lines are named so you resend only those. Nothing sent twice.

https://blog.devart.solutions/blog/inferhub-3-123-a-batch-outlives-its-hub
