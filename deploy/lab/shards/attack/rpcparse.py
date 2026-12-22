"""Walk a recording of what a head sent one ggml rpc-server: commands, and the tensors set on it.

Frame: 1 byte command, 8 bytes little-endian size, payload. SET_TENSOR (6): an rpc_tensor (296 bytes), an offset, then the data,
which is read from the END of the payload (b11417 carries one byte more than 296 + 8 before it).
"""
import collections
import struct
import sys



SET_TENSOR = 6
HELLO = 14
RPC_TENSOR = 296
F32 = 0


def tensor_header(buf, at):
    tid, ttype, tbuf = struct.unpack_from("<QIQ", buf, at)
    ne = struct.unpack_from("<4I", buf, at + 20)
    name = bytes(buf[at + 228: at + 292]).split(b"\0", 1)[0].decode("ascii", "replace")
    return tid, ttype, ne, name


def frames(path):
    data = memoryview(open(path, "rb").read())
    at = 0
    while at + 9 <= len(data):
        cmd = data[at]
        size = struct.unpack_from("<Q", data, at + 1)[0]
        if at + 9 + size > len(data):
            break
        yield cmd, data[at + 9: at + 9 + size]
        at += 9 + size


def activations(path, n_embd):
    """Every f32 tensor set on the worker whose rows are n_embd wide and whose name is not a weight: what crossed in."""
    import numpy as np
    out = []
    for cmd, payload in frames(path):
        if cmd != SET_TENSOR or len(payload) < RPC_TENSOR + 8:
            continue
        tid, ttype, ne, name = tensor_header(payload, 0)
        offset = struct.unpack_from("<Q", payload, RPC_TENSOR)[0]
        body = payload[RPC_TENSOR + 8:]
        if ttype == F32 and ne[0] == n_embd and not name.endswith(".weight") and len(body) % (4 * n_embd) == 0:
            out.append((name, offset, np.frombuffer(bytes(body), dtype=np.float32).reshape(-1, n_embd)))
    return out


if __name__ == "__main__":
    counts = collections.Counter()
    names = collections.Counter()
    for cmd, payload in frames(sys.argv[1]):
        counts[cmd] += 1
        if cmd == SET_TENSOR and len(payload) >= RPC_TENSOR:
            tid, ttype, ne, name = tensor_header(payload, 0)
            key = name if not name.startswith("blk.") else "blk.*." + name.split(".", 2)[2]
            names[(key, ttype, ne[0])] += 1
    print("commands:", dict(sorted(counts.items())))
    for (name, ttype, ne0), n in sorted(names.items(), key=lambda kv: -kv[1])[:40]:
        print(f"  {n:5}  type={ttype:<3} ne0={ne0:<7} {name}")
