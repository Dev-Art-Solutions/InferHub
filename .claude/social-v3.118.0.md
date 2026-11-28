# v3.118.0 — social copy

Blog: https://blog.devart.solutions/blog/inferhub-3-118-a-job-kept-across-a-restart

## Facebook

InferHub 3.118: a long answer submitted as a job now survives a coordinator restart. Until now an update or a crash turned every job id into a 404, and an answer nobody had fetched yet was gone.

With Jobs:Persistence=file the coordinator keeps each finished answer for its retention window and reads it back when it starts. The request itself is never written: a job cut by the restart says so and asks to be submitted again. Jobs also speak OpenAI's shape now, under /v1/jobs.

https://blog.devart.solutions/blog/inferhub-3-118-a-job-kept-across-a-restart

## X

InferHub 3.118: a job's answer survives a coordinator restart (Jobs:Persistence=file), and the prompt is never written to disk. Jobs also take OpenAI's chat body under /v1/jobs and answer with a chat.completion.

https://blog.devart.solutions/blog/inferhub-3-118-a-job-kept-across-a-restart
