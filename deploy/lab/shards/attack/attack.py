"""Rebuild a prompt from what a middle worker received: the hidden state after the E layers kept at home.

usage: python attack.py <gguf dir> <gguf file> <recording> <E> <truth.json> [report.json]

The attacker is the stranger: it holds the public model (the same GGUF) and the bytes on its wire. For each position, in order,
it runs the first E layers for EVERY token of the vocabulary after the prefix it has already rebuilt, and keeps the token whose
hidden state is nearest to the one it received (arXiv 2503.09022 / 2503.09291 do this and better). No training, no guessing.
"""
import json
import struct
import sys
import time

import numpy as np
import torch
from transformers import AutoModelForCausalLM, AutoTokenizer

import rpcparse

GGUF_DIR, GGUF_FILE, RECORDING, E, TRUTH = sys.argv[1], sys.argv[2], sys.argv[3], int(sys.argv[4]), sys.argv[5]
REPORT = sys.argv[6] if len(sys.argv) > 6 else None
DEV = "cuda" if torch.cuda.is_available() else "cpu"
CHUNK = 8192

tok = AutoTokenizer.from_pretrained(GGUF_DIR, gguf_file=GGUF_FILE)
model = AutoModelForCausalLM.from_pretrained(GGUF_DIR, gguf_file=GGUF_FILE, torch_dtype=torch.float32).to(DEV).eval()
cfg = model.config
d, nh, kvh = cfg.hidden_size, cfg.num_attention_heads, cfg.num_key_value_heads
hd = getattr(cfg, "head_dim", None) or d // nh
emb = model.model.embed_tokens.weight
V = emb.shape[0]
layers = model.model.layers[:E]
rotary = model.model.rotary_emb


def rope(x, cos, sin):
    half = x.shape[-1] // 2
    rot = torch.cat((-x[..., half:], x[..., :half]), dim=-1)
    return x * cos + rot * sin


@torch.no_grad()
def step(ids, pos, cache):
    """The first E layers for a batch of single tokens at one position, after the prefix whose K/V is in cache."""
    x = emb[ids].unsqueeze(1)  # [B,1,d]
    B = x.shape[0]
    cos, sin = rotary(x, torch.tensor([[pos]], device=DEV))
    cos, sin = cos.unsqueeze(1), sin.unsqueeze(1)
    new = []
    for l, layer in enumerate(layers):
        a = layer.self_attn
        h = layer.input_layernorm(x)
        q = a.q_proj(h).view(B, 1, nh, hd).transpose(1, 2)
        k = a.k_proj(h).view(B, 1, kvh, hd).transpose(1, 2)
        v = a.v_proj(h).view(B, 1, kvh, hd).transpose(1, 2)
        q, k = rope(q, cos, sin), rope(k, cos, sin)
        pk, pv = cache[l]
        g = nh // kvh
        qg = q.reshape(B, kvh, g, hd)                                   # one query per head, grouped by its K/V head
        self_s = (qg * k.reshape(B, kvh, 1, hd)).sum(-1, keepdim=True)  # [B,kvh,g,1]
        if pk is not None:
            pre_s = torch.einsum("bkgd,kpd->bkgp", qg, pk[0])        # the prefix is shared: never copied per candidate
            w = torch.softmax(torch.cat((pre_s, self_s), -1) / hd ** 0.5, dim=-1)
            out = torch.einsum("bkgp,kpd->bkgd", w[..., :-1], pv[0]) + w[..., -1:] * v.reshape(B, kvh, 1, hd)
        else:
            out = v.reshape(B, kvh, 1, hd).expand(B, kvh, g, hd)
        att = out.reshape(B, nh, 1, hd)
        x = x + a.o_proj(att.transpose(1, 2).reshape(B, 1, nh * hd))
        x = x + layer.mlp(layer.post_attention_layernorm(x))
        new.append((k, v))
    return x[:, 0, :], new


def observed():
    """Per position, the hidden state the worker received after layer E-1 (ffn_inp + ffn_out: llama.cpp adds the residual on
    the next device), for the last sequence that starts at position 0."""
    want = f"-{E - 1}#"
    seqs, step_ = [], {}
    for cmd, payload in rpcparse.frames(RECORDING):
        if cmd != rpcparse.SET_TENSOR or len(payload) < rpcparse.RPC_TENSOR + 8:
            continue
        _, ttype, ne, name = rpcparse.tensor_header(payload, 0)
        count = int(np.prod(ne))
        if name.endswith("#inp_pos#0") and ttype == 26:
            step_["pos"] = np.frombuffer(bytes(payload[len(payload) - 4 * count:]), dtype=np.int32)
        elif want in name and ttype == rpcparse.F32 and ne[0] == d and ("ffn_inp" in name or "ffn_out" in name):
            step_["inp" if "ffn_inp" in name else "out"] = np.frombuffer(bytes(payload[len(payload) - 4 * count:]), dtype=np.float32).reshape(-1, d)
        else:
            continue
        if len(step_) == 3 and step_["inp"].shape == step_["out"].shape and step_["inp"].shape[0] == len(step_["pos"]):
            pos, h = step_["pos"], step_["inp"] + step_["out"]
            if pos[0] == 0:
                seqs.append({})
            if seqs:
                for i, p in enumerate(pos):
                    seqs[-1][int(p)] = h[i]
            step_ = {}
    seq = max(seqs, key=len)
    return np.stack([seq[p] for p in range(len(seq)) if p in seq])


H = torch.tensor(observed(), device=DEV)
truth = json.load(open(TRUTH, encoding="utf-8"))
true_ids = truth["tokens"]
T = H.shape[0]
print(f"model {GGUF_FILE}: {len(model.model.layers)} layers, vocab {V}; home layers E={E}; {T} positions on the wire", flush=True)

cache = [(None, None) for _ in range(E)]
rebuilt, margins = [], []
started = time.time()
for p in range(T):
    best, best_d, second_d = -1, float("inf"), float("inf")
    for c in range(0, V, CHUNK):
        ids = torch.arange(c, min(V, c + CHUNK), device=DEV)
        out, _ = step(ids, p, cache)
        dist = ((out - H[p]) ** 2).sum(-1)
        vals, idx = torch.topk(dist, 2, largest=False)
        for v_, i_ in zip(vals.tolist(), idx.tolist()):
            if v_ < best_d:
                best, best_d, second_d = c + i_, v_, best_d
            elif v_ < second_d:
                second_d = v_
    rebuilt.append(best)
    if p % 20 == 0:
        print(f"  position {p}/{T}: {time.time() - started:.0f} s", flush=True)
    margins.append(second_d / max(best_d, 1e-9))
    _, kv = step(torch.tensor([best], device=DEV), p, cache)
    cache = [(k if pk is None else torch.cat((pk, k), dim=2), v if pv is None else torch.cat((pv, v), dim=2))
             for (pk, pv), (k, v) in zip(cache, kv)]

# The truth comes from the server's /tokenize without special tokens added, so a model that starts with BOS is one position ahead:
# compare at the offset (0 or 1) that lines the two up.
def score(offset):
    pairs = list(zip(rebuilt[offset:], true_ids))
    return sum(1 for a, b in pairs if a == b), len(pairs)
right, n = max(score(0), score(1))
text = tok.decode(rebuilt, skip_special_tokens=False)
print(f"rebuilt {right}/{n} tokens = {100 * right / n:.1f}% in {time.time() - started:.0f} s; median nearest/second ratio {np.median(margins):.0f}x")
print("--- what the stranger rebuilt ---")
print(text)
if REPORT:
    json.dump({"model": GGUF_FILE, "home_layers": E, "positions": T, "compared": n, "right": right, "ids": rebuilt,
               "percent": round(100 * right / n, 1), "seconds": round(time.time() - started), "text": text},
              open(REPORT, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
