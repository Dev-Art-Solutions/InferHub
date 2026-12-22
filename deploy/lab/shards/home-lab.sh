#!/usr/bin/env bash
# Phase 181: a community group whose ends stay home. shard-h is the operator's own node (not in the community) and heads the
# group with HomeLayers=2; shard-b and shard-c opted into community groups. The coordinator must pick b and c for the middle,
# the head must report its CPU's first two layers and its worker's last two plus the output, the split model must answer, and a
# stranger that tries to reach the head's worker through the tunnel must be turned away.
#
#   LAB_MODEL_DIR=D:/models LAB_MODEL=qwen2.5-0.5b-instruct-q4_k_m.gguf ./home-lab.sh
set -u
export MSYS_NO_PATHCONV=1
: "${LAB_MODEL_DIR:?set LAB_MODEL_DIR to the directory holding the GGUF}"
MODEL=${LAB_MODEL:-llama31-8b.gguf}
GROUP=home-split
H="Authorization: Bearer adm135"
C="Authorization: Bearer cli135"
OUT=${LAB_OUT:-C:/tmp}

docker rm -f lab-hub shard-h shard-b shard-c >/dev/null 2>&1
docker network rm lab135 >/dev/null 2>&1
docker network create lab135 >/dev/null
docker run -d --name lab-hub --network lab135 -p 15080:8080 \
  -e Auth__NodeEnrollmentSecret=lab135 -e Auth__AdminApiKeys__0=adm135 -e Auth__ApiKeys__0=cli135 \
  -e Identity__Enabled=true -e Identity__DataDirectory=/data/identity \
  -e "ShardGroups__${GROUP}__Mode=community" -e "ShardGroups__${GROUP}__Head=shard-h" -e "ShardGroups__${GROUP}__Workers=2" \
  -e "ShardGroups__${GROUP}__HomeLayers=2" -e "ShardGroups__${GROUP}__Model=$MODEL" -e "ShardGroups__${GROUP}__Context=2048" \
  "${HUB_IMAGE:-inferhub-coordinator:dev}" >/dev/null
for _ in $(seq 1 30); do curl -s -o /dev/null -w "%{http_code}" -H "$H" localhost:15080/api/admin/nodes | grep -q 200 && break; sleep 1; done

for n in h b c; do
  token=$(curl -s -X POST -H "$H" -H "Content-Type: application/json" -d "{\"label\":\"shard-$n\"}" \
    localhost:15080/api/admin/identity/tokens | sed -n 's/.*"token":"\([^"]*\)".*/\1/p')
  extra=()
  if [ "$n" = h ]; then
    extra+=(-v "$LAB_MODEL_DIR:/models:ro" -e Node__Shards__AllowHead=true -e Node__Shards__ModelsDir=/models)
  else
    extra+=(-e Node__Shards__Community=true -e Node__Shards__CommunityAcceptRisk=true)
  fi
  docker run -d --name "shard-$n" --network lab135 --memory 4g --cpus 4 \
    -e Coordinator__Url=http://lab-hub:8080/ -e Coordinator__EnrollmentSecret=lab135 -e "Coordinator__EnrollmentToken=$token" \
    -e "Node__Name=shard-$n" -e Node__Shards__Enabled=true -e Node__Shards__RamGiB=3 -e Node__Shards__Threads=4 \
    -e "Node__Shards__TunnelAdvertise=shard-$n:50053" "${extra[@]}" "${NODE_IMAGE:-inferhub-lab-node:dev}" >/dev/null
done

for _ in $(seq 1 150); do
  curl -s -H "$H" localhost:15080/api/admin/shards/groups | grep -q '"state":"running"' && break; sleep 2
done
curl -s -H "$H" localhost:15080/api/admin/shards/groups > "$OUT/home-groups.json"
echo "== the group"
grep -o '"members":\[[^]]*\]\|"ready":[a-z]*\|"homeLayers":[0-9]*\|"state":"[a-z]*"\|"why":"[^"]*"' "$OUT/home-groups.json" | sort -u
echo "== who holds which layers (the head twice: its CPU, then its own worker)"
sleep 3; curl -s -H "$H" localhost:15080/api/admin/shards/groups > "$OUT/home-groups.json"
node -e '
const groups = JSON.parse(require("fs").readFileSync(process.argv[1], "utf8"));
for (const g of Array.isArray(groups) ? groups : groups.groups ?? [])
  for (const l of g.reported?.layers ?? []) console.log(`layers ${l.name} ${l.first}-${l.first + l.count - 1}${l.output ? " +output" : ""}`);
' "$OUT/home-groups.json"
echo "== the head's llama-server"
docker exec shard-h sh -c 'for p in /proc/[0-9]*; do tr "\0" " " < $p/cmdline 2>/dev/null; echo; done' | grep -o "llama-server.*" | grep -o -- "--rpc [^ ]*\|-ngl [0-9]*\|--tensor-split [^ ]*\|--no-op-offload" | tr '\n' ' '; echo

for _ in $(seq 1 30); do curl -s -H "$C" localhost:15080/v1/models | grep -q "\"$GROUP\"" && break; sleep 2; done
Q="{\"model\":\"$GROUP\",\"messages\":[{\"role\":\"user\",\"content\":\"Name the three most important ideas in distributed computing.\"}],\"max_tokens\":48,\"temperature\":0,\"seed\":1}"
echo "== without acceptance"
curl -s -o "$OUT/h1.json" -w "HTTP %{http_code} " -H "$C" -H "Content-Type: application/json" localhost:15080/v1/chat/completions -d "$Q"; grep -o '"message":"[^"]\{0,80\}' "$OUT/h1.json"
echo "== with X-InferHub-Community: accept"
curl -s -o "$OUT/h2.json" -w "HTTP %{http_code}\n" -H "$C" -H "X-InferHub-Community: accept" -H "Content-Type: application/json" localhost:15080/v1/chat/completions -d "$Q"
grep -o '"content":"[^"]\{0,120\}' "$OUT/h2.json"

echo "== a stranger dials the head's worker through its own tunnel"
curl -s -H "$H" localhost:15080/api/admin/nodes > "$OUT/home-nodes.json"
door=$(node -e '
const read = JSON.parse(require("fs").readFileSync(process.argv[1], "utf8"));
const b = (Array.isArray(read) ? read : read.nodes).find(n => n.name === "shard-b");
const p = (b?.shards?.peers ?? []).find(p => p.name === "shard-h");
console.log(p?.local ?? "");
' "$OUT/home-nodes.json")
echo "shard-b's door to shard-h: ${door:-none}"
if [ -n "$door" ]; then
  # An RPC HELLO (command 14, no input); a worker answers with its version — a refused tunnel closes.
  got=$(docker exec shard-b bash -c "exec 3<>/dev/tcp/${door%:*}/${door#*:}; printf '\x0e\x00\x00\x00\x00\x00\x00\x00\x00' >&3; timeout 3 cat <&3 | wc -c" 2>/dev/null)
  echo "bytes back from shard-h's worker: ${got:-0}"
fi
sleep 1; docker logs shard-h 2>&1 | grep -o "may not reach this node's worker[^)]*)" | head -1
echo "== and the head still reaches the strangers' workers: answered again"
curl -s -o "$OUT/h3.json" -w "HTTP %{http_code}\n" -H "$C" -H "X-InferHub-Community: accept" -H "Content-Type: application/json" localhost:15080/v1/chat/completions -d "$Q"
first=$(grep -o '"content":"[^"]\+' "$OUT/h2.json"); again=$(grep -o '"content":"[^"]\+' "$OUT/h3.json")
[ -n "$first" ] && [ "$first" = "$again" ] && echo "SAME TEXT twice"
