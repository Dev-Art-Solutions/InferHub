# InferHub v3.119.0

If a connection drops after the coordinator accepts a text job, the client may never see its ID.
Send an `Idempotency-Key` on `POST /v1/jobs` or `POST /api/jobs` to make the submit safe to retry.

- Repeating the same request with the same key on the same coordinator returns `202 Accepted`,
  the original job ID and `Location`, and its current status.
- Reusing the key with a different valid request returns `409 Conflict`.
- Keys are scoped to the client and follow the job's retention, deletion and eviction.
- With `Jobs:Persistence=file`, the association survives a restart using digests. An interrupted job
  still reports `hub_restarted`. Use a fresh key to start a new execution after that failure.

Existing clients can omit the header. In a cluster, direct a retry to the original coordinator.

[Text job retry documentation](https://inferhub.devart.solutions/#idocs_job_retries)
