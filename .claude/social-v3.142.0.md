# v3.142.0 — social copy

Blog: https://blog.devart.solutions/blog/inferhub-3-142-ends-at-home

## Facebook

InferHub 3.142: your own machine keeps the text — and we tried to take it back.

InferHub can split one model across machines that other people lent. One of those machines, the head, used to read every prompt and every answer in plain text. Now your own node can be the head: it keeps the first and last layers and the output, and the lent machines only run the middle.

Then we attacked the middle ourselves. From what a middle machine receives on the wire, the same public model and a search over the vocabulary gave back every token of our test prompt — a name, a PIN, an address and the answer — with 1, 2, 4 and 8 layers kept at home. 119 of 119 on Qwen2.5 0.5B, 121 of 121 on Llama 3.2 1B, in minutes on one gaming GPU.

So a split model is more capacity, not privacy. What changes is who holds your text in plain form: your machine instead of a stranger's. The attack is in the repository.

https://blog.devart.solutions/blog/inferhub-3-142-ends-at-home

## X

InferHub 3.142: a split model can keep its first and last layers on your own node. We then attacked the middle: every token of the prompt came back (119/119, 121/121). More capacity, not privacy — and the attack ships in the repo.

https://blog.devart.solutions/blog/inferhub-3-142-ends-at-home
