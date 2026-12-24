# Social copy for v3.144.0 (unposted)

## Facebook

InferHub 3.144 is out. Each client of an InferHub coordinator can have its own limits: requests per minute, requests at once, tokens per day. Chat has respected them for a long time. Adding documents to a collection and searching it did not: those requests were counted against the client and never refused, so a key with a spent daily budget could keep ingesting. Now they take the same limits as a chat, with the same 429 and 402 answers. Clients with no limits see no change.

We ran the published release against a real node: every one of those routes now refuses the second request in the minute. The same check on 3.143 let them all through.

https://blog.devart.solutions/blog/inferhub-3-144-retrieval-limits

## X

InferHub 3.144: ingesting, writing vectors from text and searching a collection now count against a client's rate and daily budget, like a chat. Before, they were counted and refused nothing.

https://blog.devart.solutions/blog/inferhub-3-144-retrieval-limits
