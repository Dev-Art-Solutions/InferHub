# What the middle of a split model sees (phase 181)

A split model sends each worker the hidden state that comes out of the layers before it. This directory records exactly that, on the
wire, and rebuilds the prompt from it. It is the gate of phase 181 and the reason InferHub never calls a split model private.

- `victim.sh` runs a split model the way a 3.142 head runs a group whose ends stay home: the first `E` layers on the head's CPU
  (`-ngl n+1-E`), the middle on a "stranger's" `ggml-rpc-server` behind `rpcproxy.py`, the last `E` layers and the output on the head's
  own worker. It asks one chat at temperature 0 and writes `truth.json` (the tokens the server processed).
- `rpcproxy.py` keeps every byte the head sends the stranger's worker. That is all a stranger needs: its own machine terminates the
  tunnel, so it sees this on loopback.
- `rpcparse.py` walks the recording (`python rpcparse.py rec.bin` lists the commands and tensors).
- `attack.py` is the stranger. It holds the same public GGUF and, position by position, runs the first `E` layers for every token of
  the vocabulary after the prefix it has already rebuilt, and keeps the token whose hidden state is nearest. No training.

```
LLAMA_DIR=<llama.cpp with ggml-rpc-server> PY=<python> ./victim.sh <model.gguf> <layers> <E> rec.bin prompt.txt --no-op-offload
python -I attack.py <gguf dir> <gguf file> rec.bin <E> truth.json report.json      # torch + transformers + gguf; a GPU helps
```

## What it found (2026-12-22, llama.cpp b11417, one RTX 3090 Ti)

The prompt: *My name is Dimitar Kolev and my bank PIN is 4417. Please write a short apology to my landlord Maria about the late rent
for flat 12 on Vitosha Street.* — 48 tokens answered.

| Model | Layers kept home at each end | Tokens rebuilt | Time |
|---|---|---|---|
| Qwen2.5-0.5B-Instruct Q4_K_M (24 layers) | 1 | 119 / 119 | 55 s |
| | 2 | 119 / 119 | 117 s |
| | 4 | 119 / 119 | 228 s |
| | 8 | 119 / 119 | 468 s |
| Llama 3.2 1B (16 layers) | 2 | 121 / 121 | 365 s |

The system prompt, the name, the PIN, the street and the answer came back word for word. The nearest candidate was hundreds of times
nearer than the second, so there was never a close call to get lucky on. The stranger's worker received no weight of the home layers.

**What would not help:** more layers at home (it only costs the attacker minutes), a quantized model (the Qwen file is Q4_K_M), the second
stranger in a chain (its input is the hidden state after more layers; the same search with more of them). Published work rebuilds prompts
from hidden states with learned inverters as well (arXiv 2503.09022, 2503.09291).

The recordings are not kept here: they contain the prompt.
