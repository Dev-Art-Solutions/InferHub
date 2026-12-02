# v3.122.0 — social copy

Blog: https://blog.devart.solutions/blog/inferhub-3-122-a-file-of-requests-in-a-file-of-answers-out

## Facebook

InferHub 3.122 speaks OpenAI's Batch API. Upload a file with ten thousand requests, create a batch, and come back for a file of answers. Any OpenAI SDK works unchanged.

Each line goes through the same limits, routing and usage counting as a normal request, a few at a time and behind interactive traffic. A busy fleet is waited out instead of failing the line. Nothing is written to disk: prompts and answers stay in memory for a day, then they are gone.

https://blog.devart.solutions/blog/inferhub-3-122-a-file-of-requests-in-a-file-of-answers-out

## X

InferHub 3.122: OpenAI's Batch API on your own machines. A file of requests in, a file of answers out, a few at a time and behind interactive traffic. Nothing written to disk.

https://blog.devart.solutions/blog/inferhub-3-122-a-file-of-requests-in-a-file-of-answers-out
