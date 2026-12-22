#!/usr/bin/env bash
# victim.sh <model gguf> <layers n> <home layers E> <record file> <prompt file> [extra llama-server args...]
# A split model the way InferHub 181 runs it: first E layers on the head's CPU, the middle on a stranger's worker
# (behind the recording proxy), the last E layers + output on the head's own worker. E=0: 136's layout, own worker first.
set -u
M="$1"; N="$2"; E="$3"; REC="$4"; PROMPT="$5"; shift 5
L=${LLAMA_DIR:?set LLAMA_DIR to a llama.cpp build with ggml-rpc-server and llama-server}
PY=${PY:-python}
rm -f "$REC"
"$L/ggml-rpc-server" -p 50081 -t 4 > stranger.log 2>&1 & S=$!
"$L/ggml-rpc-server" -p 50082 -t 4 > own.log 2>&1 & O=$!
"$PY" "$(dirname "$0")/rpcproxy.py" 50083 50081 "$REC" > proxy.log 2>&1 & P=$!
sleep 2
if [ "$E" -gt 0 ]; then
  NGL=$((N + 1 - E)); TS="$((N - 2 * E)),$((E + 1))"; RPC="127.0.0.1:50083,127.0.0.1:50082"
else
  NGL=999; TS="1,1"; RPC="127.0.0.1:50082,127.0.0.1:50083"
fi
"$L/llama-server" -m "$M" --rpc "$RPC" --device RPC0,RPC1 -ngl "$NGL" --tensor-split "$TS" -c 2048 --host 127.0.0.1 --port 18181 -t 4 "$@" > head.log 2>&1 & H=$!
for i in $(seq 1 120); do curl -s -o /dev/null -w "%{http_code}" http://127.0.0.1:18181/health 2>/dev/null | grep -q 200 && break; sleep 1; done
"$PY" - "$PROMPT" <<'EOF'
import json, sys, urllib.request
prompt = open(sys.argv[1], encoding="utf-8").read()
def post(path, body):
    req = urllib.request.Request("http://127.0.0.1:18181" + path, data=json.dumps(body).encode(), headers={"Content-Type": "application/json"})
    return json.load(urllib.request.urlopen(req, timeout=600))
messages = [{"role": "user", "content": prompt}]
answer = post("/v1/chat/completions", {"messages": messages, "temperature": 0, "max_tokens": 48, "seed": 1, "cache_prompt": False})
text = answer["choices"][0]["message"]["content"]
rendered = post("/apply-template", {"messages": messages})["prompt"]
tokens = post("/tokenize", {"content": rendered + text, "add_special": False, "parse_special": True})["tokens"]
json.dump({"prompt": prompt, "answer": text, "rendered": rendered, "tokens": tokens}, open("truth.json", "w", encoding="utf-8"), ensure_ascii=False)
print("answer:", text)
print("tokens:", len(tokens))
EOF
grep -E "offloaded|CPU_Mapped|RPC0|RPC1" head.log | grep -i -E "model buffer|offload" | head -8
kill $H $P $S $O 2>/dev/null; wait 2>/dev/null
ls -l "$REC"
