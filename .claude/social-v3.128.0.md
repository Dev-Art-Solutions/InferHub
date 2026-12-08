# v3.128.0 — social copy

Blog: https://blog.devart.solutions/blog/inferhub-3-128-an-embedding-takes-the-door-a-chat-takes (not posted yet — see .claude/blog-v3.128.0.md)

## Facebook

InferHub 3.128: the limits you set for a client now hold for embeddings too.

Until now a client allowed to use one chat model could still embed with any model on your fleet, and a spent daily budget stopped nothing. From this version embeddings get the same checks as chat: allowed models, requests per minute, tokens per day. They also wait their turn when every machine is busy, and are sent to another machine when one drops out.

If a client has a list of allowed models and embeds directly, add its embedding model to the list before you upgrade.

https://blog.devart.solutions/blog/inferhub-3-128-an-embedding-takes-the-door-a-chat-takes

## X

InferHub 3.128: a client's limits now hold for embeddings too. Allowed models, requests per minute and the daily token budget are checked as they are for chat. Embeddings also wait for a busy fleet and move to another machine when one drops out.

https://blog.devart.solutions/blog/inferhub-3-128-an-embedding-takes-the-door-a-chat-takes
