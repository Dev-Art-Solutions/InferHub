# Social copy for v3.146.0 (unposted)

## Facebook

InferHub 3.146 is out. Ollama lists a model as nomic-embed-text:latest and answers to nomic-embed-text. The InferHub coordinator only knew the long name, so a client that asked for the short one got "not found" with the model right there. Its own default embedding model had the same problem, so document search on an Ollama node did not work until you edited a setting.

Now the two names are one model: in chats, embeddings, document search and the model list of a key. The name a node lists still wins, and nothing needs configuring.

Checked live on the published release: 13 of 13 on the coordinator, 5 of 5 on a node running on its own.

https://blog.devart.solutions/blog/inferhub-3-146-a-name-without-latest

## X

InferHub 3.146: "phi3" and "phi3:latest" are now one model, as they are in Ollama. Chats, embeddings, document search and key lists alike. The default embedding model now works on an Ollama node as shipped.

https://blog.devart.solutions/blog/inferhub-3-146-a-name-without-latest
