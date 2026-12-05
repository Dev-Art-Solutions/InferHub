# v3.124.0 — social copy

Blog: https://blog.devart.solutions/blog/inferhub-3-124-tool-weights-for-a-sealed-node

## Facebook

InferHub 3.124: on a sealed node, the speech, voice, reranking and picture tools now download their models through the coordinator, like everything else on that node.

The tools ask the node, and the node asks its coordinator. They never hold the node's credentials. The coordinator's cache and its list of approved models still apply, so a tool asking for a model that is not approved gets an error saying what the administrator should do. This release also makes speech-to-text work again in the tools container.

https://blog.devart.solutions/blog/inferhub-3-124-tool-weights-for-a-sealed-node

## X

InferHub 3.124: a sealed node's speech, voice and picture tools now download their models through the coordinator. The coordinator's cache and its approved models apply, and the tools never hold the node's credentials.

https://blog.devart.solutions/blog/inferhub-3-124-tool-weights-for-a-sealed-node
