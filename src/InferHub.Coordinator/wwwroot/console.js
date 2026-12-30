// Management console for InferHub.
//
// The admin bearer key lives in this closure for the lifetime of the tab —
// never localStorage / sessionStorage.
(() => {
  let adminKey = null;
  const rowMessages = new Map();      // nodeId -> { text, isError }
  const pendingActions = new Set();   // `${nodeId}:${action}` while a request is in flight
  const draining = new Map();         // nodeId -> { startedAt }

  const STATUS_POLL_MS = 5000;        // /api/status (metrics, uptime, models)
  const NODES_POLL_MS = 3000;         // /api/admin/nodes fallback when stream is down
  const STREAM_RECONNECT_MIN_MS = 1000;
  const STREAM_RECONNECT_MAX_MS = 15000;

  let streamAbort = null;
  let streamReconnectDelay = STREAM_RECONNECT_MIN_MS;
  let streamState = "connecting"; // 'connecting' | 'live' | 'polling' | 'offline'
  let nodesPollHandle = null;
  let statusPollHandle = null;

  let latestNodes = [];
  let latestShardGroups = []; // phase 144: /api/admin/shards/groups, for the auto groups
  let latestStatus = null;
  let collectionsPollHandle = null;

  // The documents panel talks to the *client*-scoped API (Auth:ApiKeys), so it holds its own key.
  let clientKey = null;
  let documentsCollection = null;
  let documentsCollectionsSignature = "";

  const VECTOR_FEED_MAX = 40;
  const vectorFeed = [];    // newest first

  const modelCommands = new Map();  // commandId -> latest ModelCommandProgress frame (newest render on top)

  // ---------------------------------------------------------------- formatting

  const fmtSeconds = (s) => {
    if (s == null) return "—";
    if (s < 60) return `${s.toFixed(0)}s`;
    const m = Math.floor(s / 60), r = Math.floor(s % 60);
    if (m < 60) return `${m}m ${r}s`;
    const h = Math.floor(m / 60);
    return `${h}h ${m % 60}m`;
  };

  const fmtBytes = (b) => {
    if (b == null) return "—";
    const units = ["B", "KB", "MB", "GB", "TB"];
    let i = 0, v = Number(b);
    while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
    return `${v.toFixed(v >= 100 || i === 0 ? 0 : 1)} ${units[i]}`;
  };

  const fmtRelativeAge = (iso) => {
    if (!iso) return "—";
    const then = Date.parse(iso);
    if (Number.isNaN(then)) return "—";
    const sec = Math.max(0, (Date.now() - then) / 1000);
    return `${fmtSeconds(sec)} ago`;
  };

  const escapeHtml = (value) => String(value ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");

  const statePill = (node) => {
    const pills = [];
    if (node.ageSeconds < 15) pills.push(`<span class="pill pill-ok">online</span>`);
    else if (node.ageSeconds < 30) pills.push(`<span class="pill pill-warn">stale</span>`);
    else pills.push(`<span class="pill pill-err">missing</span>`);

    if (draining.has(node.nodeId)) {
      pills.push(`<span class="pill pill-warn">draining</span>`);
    } else if (node.cordoned) {
      pills.push(`<span class="pill pill-warn">cordoned</span>`);
    }

    // Phases 113/116. The owner's pause, not the admin's cordon: idle, paused, outside its sharing hours or
    // its day's allowance used. Neutral, because it is the node working as its owner set it.
    if (node.sharing?.paused === true) {
      const until = node.sharing.resumesAtUtc ? ` · until ${new Date(node.sharing.resumesAtUtc).toLocaleString([], { weekday: "short", hour: "2-digit", minute: "2-digit" })}` : "";
      pills.push(`<span class="pill" title="${escapeHtml(node.sharing.reason ?? "")}">not sharing${escapeHtml(until)}</span>`);
    }

    // Phase 122. Neutral: the owner's choice. It reaches nothing but this hub, and downloads only through Relay.
    if (node.sealed === true) {
      pills.push(`<span class="pill" title="Node:Sealed — reaches nothing outside its network but this coordinator; downloads only through Relay">sealed</span>`);
    }

    // Phase 134. The slice this node's owner offered groups (Node:Shards), its worker's state and protocol. Neutral while
    // it runs — the owner's choice working; a warning when it cannot, because a group would count on it.
    if (node.shards) {
      const s = node.shards;
      const gib = (mib) => `${Math.round((mib ?? 0) / 1024)} GiB`;
      const what = [s.ramMiB > 0 ? `${gib(s.ramMiB)} RAM` : null, s.vramMiB > 0 ? `${gib(s.vramMiB)} card` : null].filter(Boolean).join(" + ");
      const proto = s.protocol ? ` · RPC ${escapeHtml(s.protocol)}` : "";
      const tip = [`Node:Shards — a llama.cpp RPC worker on ${s.endpoint ?? "127.0.0.1"} (this machine only)`, ...(s.devices ?? []), s.lastError].filter(Boolean).join("\n");
      const cls = s.state === "running" ? "pill" : s.state === "starting" ? "pill pill-warn" : "pill pill-err";
      pills.push(`<span class="${cls}" title="${escapeHtml(tip)}">offers groups ${escapeHtml(what)}${proto} · ${escapeHtml(s.state)}</span>`);
      // Phase 138: its owner opted it into community groups — machines of other owners see what passes through it.
      if (s.community === true) {
        pills.push(`<span class="pill pill-warn" title="Node:Shards:Community — joins groups with machines of other owners, who see what passes through">community</span>`);
      }
    }

    // Phase 69. Beside `online`, not instead of it: the connection genuinely is up, and saying so
    // while the backend is down is the whole of what this row has to communicate.
    if (node.backendHealth && node.backendHealth !== "healthy") {
      pills.push(`<span class="pill pill-err">backend ${escapeHtml(node.backendHealth)}</span>`);
    }

    // Phase 82. Same posture as the backend-health pill above: visible beside "online" rather than
    // instead of it, because the connection genuinely is up and the box is simply over its own cap.
    if (node.resourceThrottled === true) {
      pills.push(`<span class="pill pill-warn">resource capped</span>`);
    }

    // Phase 86. An on-demand node's card: who holds it, free, or between two services. Neutral
    // rather than a warning — a card changing hands is this mode working, not a fault.
    if (node.onDemand) {
      const gpu = node.onDemand.switching
        ? "gpu switching"
        : node.onDemand.holder ? `gpu ${escapeHtml(node.onDemand.holder)}` : "gpu free";
      const waiting = node.onDemand.waiting > 0 ? ` (${node.onDemand.waiting} waiting)` : "";
      pills.push(`<span class="pill">${gpu}${waiting}</span>`);
    }

    return pills.join(" ");
  };

  const labelChips = (labels) => {
    if (!labels) return "—";
    const entries = Object.entries(labels);
    if (entries.length === 0) return "—";
    return `<div class="labels">${entries.map(([k, v]) =>
      `<span class="label-chip">${escapeHtml(k)}=${escapeHtml(v)}</span>`).join("")}</div>`;
  };

  // Phase 40. What this node is routed for. "—" is a real state and it means the node holds no
  // models, or its operator turned every kind off — either way, nothing will be sent to it.
  const capabilityChips = (capabilities) => {
    if (!capabilities || capabilities.length === 0) return "—";
    return `<div class="labels">${capabilities.map(c =>
      `<span class="label-chip">${escapeHtml(c)}</span>`).join("")}</div>`;
  };

  // Phase 43. Which profile this node is under and whether it took. "conflict" is the hub's own
  // answer — two profiles match and neither was sent — and a refusal is shown with its reason,
  // because "I wrote a profile and that box still does what it did before" is the whole question.
  const profileCell = (node) => {
    const p = node.profile;
    if (!p) return "—";

    const title = p.status === "conflict"
      ? `matched by: ${(p.conflicts || []).join(", ")}`
      : (p.refusals || []).map(r => `${r.item}: ${r.reason}`).join("\n");

    const name = p.name ? `${escapeHtml(p.name)}@${p.revision}` : "—";
    return `<div class="last-action" title="${escapeHtml(title)}"><strong>${name}</strong><br>` +
      `<span class="profile-${escapeHtml(p.status)}">${escapeHtml(p.status)}</span>` +
      `${p.refusals && p.refusals.length ? ` (${p.refusals.length} refused)` : ""}</div>`;
  };

  const lastActionCell = (node) => {
    if (!node.lastAction) return "—";
    const by = node.lastAction.by ? ` by ${escapeHtml(node.lastAction.by)}` : "";
    return `<div class="last-action"><strong>${escapeHtml(node.lastAction.action)}</strong>${by}<br>${escapeHtml(fmtRelativeAge(node.lastAction.atUtc))}</div>`;
  };

  // ---------------------------------------------------------------- auth state

  const setAuthState = (state) => {
    const el = document.getElementById("auth-state");
    const bar = document.getElementById("auth-bar");
    const clearBtn = document.getElementById("auth-clear");
    el.className = `auth-state ${state.kind ?? ""}`.trim();
    el.textContent = state.text;
    bar.classList.toggle("warn", state.kind === "missing");
    clearBtn.disabled = !adminKey;
  };

  const setKey = (value) => {
    adminKey = value && value.trim().length > 0 ? value.trim() : null;
    setAuthState(adminKey
      ? { kind: "ok", text: "set for this tab" }
      : { kind: "missing", text: "not set (read-only)" });
  };

  const promptForKey = (reason) => {
    const message = reason
      ? `${reason}\n\nEnter admin bearer key:`
      : "Enter admin bearer key:";
    const value = window.prompt(message, "");
    if (value === null) return false;
    setKey(value);
    return adminKey !== null;
  };

  // ---------------------------------------------------------------- toasts

  const toast = (title, body, kind) => {
    const container = document.getElementById("toasts");
    if (!container) return;
    const el = document.createElement("div");
    el.className = `toast ${kind ?? ""}`.trim();
    const titleHtml = title ? `<div class="toast-title">${escapeHtml(title)}</div>` : "";
    const bodyHtml = body ? `<div class="toast-body">${escapeHtml(body)}</div>` : "";
    el.innerHTML = titleHtml + bodyHtml;
    container.appendChild(el);
    const dwell = kind === "err" ? 8000 : 3500;
    setTimeout(() => {
      el.style.transition = "opacity 0.2s";
      el.style.opacity = "0";
      setTimeout(() => el.remove(), 220);
    }, dwell);
  };

  // ---------------------------------------------------------------- stream state

  const setStreamState = (state) => {
    streamState = state;
    const el = document.getElementById("stream-state");
    if (!el) return;
    const labels = {
      connecting: ["polling", "connecting…"],
      live: ["live", "live"],
      polling: ["polling", "polling (no stream)"],
      offline: ["offline", "offline"]
    };
    const [css, label] = labels[state] ?? labels.offline;
    el.className = `stream-pill ${css}`;
    el.textContent = label;
  };

  // ---------------------------------------------------------------- HTTP

  const adminHeaders = (extra) => {
    const h = { "Accept": "application/json" };
    if (adminKey) h["Authorization"] = `Bearer ${adminKey}`;
    return Object.assign(h, extra ?? {});
  };

  const fetchAdminNodes = async () => {
    const res = await fetch("/api/admin/nodes", { headers: adminHeaders() });
    if (res.status === 401) {
      const reprompted = promptForKey("Admin key required or invalid.");
      if (!reprompted) return null;
      return fetchAdminNodes();
    }
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    return res.json();
  };

  // The fleet poll. It sent NO credential until phase 60, which worked only where the loopback
  // exemption applied — never inside a container, because the hub sees the bridge gateway rather
  // than a loopback address. Every panel on this page hangs off this call, so a hub in Docker
  // showed an empty console and a 401 every five seconds.
  //
  // The admin key first: it is the key this console is built around, and /api/status accepts one
  // from v3.28. The client key is the fallback for an operator who only pasted that one.
  const fetchStatus = async () => {
    const headers = { "Accept": "application/json" };
    const key = adminKey ?? clientKey;
    if (key) headers["Authorization"] = `Bearer ${key}`;
    const res = await fetch("/api/status", { headers });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    return res.json();
  };

  const callAdminAction = async (nodeId, action) => {
    if (!adminKey && !promptForKey("Admin key required for this action.")) {
      throw new Error("admin key not provided");
    }
    const res = await fetch(`/api/admin/nodes/${encodeURIComponent(nodeId)}/${action}`, {
      method: "POST",
      headers: adminHeaders()
    });
    if (res.status === 401) {
      const reprompted = promptForKey("Admin key rejected.");
      if (!reprompted) throw new Error("admin key rejected");
      return callAdminAction(nodeId, action);
    }
    if (!res.ok) {
      let detail = `HTTP ${res.status}`;
      try {
        const body = await res.json();
        if (body && body.error) detail = body.error;
      } catch { /* ignore */ }
      throw new Error(detail);
    }
    return res.json().catch(() => ({}));
  };

  // ---------------------------------------------------------------- rendering

  const renderStats = (snapshot) => {
    const cards = [
      ["Requests total", snapshot.requestsTotal ?? 0],
      ["In-flight", snapshot.requestsInFlight ?? 0],
      ["Completed", snapshot.requestsCompleted ?? 0],
      ["Failed", snapshot.requestsFailed ?? 0],
      ["Failovers", `${snapshot.failoversSucceeded ?? 0} / ${snapshot.failoversAttempted ?? 0}`],
      ["Nodes evicted", snapshot.nodesEvicted ?? 0],
    ];
    document.getElementById("stats").innerHTML = cards.map(([label, value]) =>
      `<div class="card"><div class="stat-label">${label}</div><div class="stat">${value}</div></div>`
    ).join("");
  };

  const isPending = (nodeId, action) => pendingActions.has(`${nodeId}:${action}`);
  const anyPending = (nodeId) =>
    isPending(nodeId, "cordon")
      || isPending(nodeId, "uncordon")
      || isPending(nodeId, "drain")
      || isPending(nodeId, "deregister");

  const actionButtons = (node) => {
    const drainingNow = draining.has(node.nodeId);
    const pending = anyPending(node.nodeId);
    const safeId = encodeURIComponent(node.nodeId);

    const btns = [];
    if (node.cordoned) {
      btns.push(`<button class="primary" data-action="uncordon" data-node="${safeId}" ${pending ? "disabled" : ""}>Uncordon</button>`);
    } else {
      btns.push(`<button data-action="cordon" data-node="${safeId}" ${pending || drainingNow ? "disabled" : ""}>Cordon</button>`);
    }
    btns.push(`<button data-action="drain" data-node="${safeId}" ${pending || drainingNow ? "disabled" : ""}>${drainingNow ? "Draining…" : "Drain"}</button>`);
    btns.push(`<button class="danger" data-action="deregister" data-node="${safeId}" ${pending ? "disabled" : ""}>Deregister</button>`);
    return btns.join(" ");
  };

  // Phase 135. Node × node: the round trip each node measured to each peer through its tunnel. A blank cell is a pair the
  // hub did not list (no certificate, another organisation, a worker not running); an error is the dialling node's own words.
  const renderShardTunnels = (nodes) => {
    const head = document.getElementById("shard-tunnels-head");
    const body = document.getElementById("shard-tunnels");
    if (!head || !body) return;
    const offering = (nodes ?? []).filter(n => n.shards);
    if (offering.length === 0) {
      head.innerHTML = "";
      body.innerHTML = `<tr><td class="empty">No node offers memory to groups (Node:Shards).</td></tr>`;
      return;
    }
    head.innerHTML = `<tr><th>From \\ to</th>${offering.map(n => `<th>${escapeHtml(n.name)}</th>`).join("")}<th title="GGUF files in Node:Shards:ModelsDir — what an auto group can be headed with (phase 144)">Group files</th><th>Tunnel</th></tr>`;
    body.innerHTML = offering.map(n => {
      const peers = new Map((n.shards.peers ?? []).map(p => [p.nodeId, p]));
      const cells = offering.map(to => {
        if (to.nodeId === n.nodeId) return `<td class="matrix-no">—</td>`;
        const p = peers.get(to.nodeId);
        if (!p) return `<td class="matrix-no" title="not listed by this hub">·</td>`;
        if (p.error) return `<td><span class="pill pill-err" title="${escapeHtml(p.error)}">no answer</span></td>`;
        if (p.rttMs == null) return `<td class="matrix-no" title="${escapeHtml(p.local ?? "")}">measuring…</td>`;
        const cls = p.rttMs < 2 ? "pill pill-ok" : p.rttMs < 40 ? "pill pill-warn" : "pill pill-err";
        // Phase 139: a pair with no direct path meets at this hub's relay — the same tunnel, by way of the coordinator.
        const relayed = p.via === "relay" ? ` <span class="pill pill-warn" title="no direct path: through this coordinator's relay (ShardRelay), which passes the tunnel and cannot read it">relay</span>` : "";
        return `<td><span class="${cls}" title="${escapeHtml(`${p.endpoint} · local ${p.local ?? "—"}`)}">${p.rttMs.toFixed(p.rttMs < 10 ? 2 : 0)} ms</span>${relayed}</td>`;
      }).join("");
      const t = n.shards.tunnel;
      const waits = !t || !t.relay ? "" : t.relayError ? ` <span class="pill pill-err" title="${escapeHtml(t.relayError)}">relay: no</span>` : ` <span class="pill" title="Node:Shards:TunnelRelay — may meet peers at the coordinator's relay when there is no direct path">relay ok</span>`;
      const tunnel = !t ? "—" : t.off ? `<span class="pill pill-err" title="${escapeHtml(t.off)}">off</span>` : `<code>${escapeHtml(t.advertise ?? `:${t.port}`)}</code>${waits}`;
      // Phase 144: the files this node could head a group with, and whether its owner lets it (Node:Shards:AllowHead).
      const files = (n.shards.models ?? []).map(f => `<code title="${f.layers ?? "?"} layers">${escapeHtml(f.name)}</code> ${(f.mib / 1024).toFixed(1)} GiB`).join("<br>");
      const mayHead = n.shards.mayHead ? ` <span class="pill" title="Node:Shards:AllowHead — the coordinator may make it a group's head">may head</span>` : "";
      return `<tr><td>${escapeHtml(n.name)}</td>${cells}<td>${files || `<span class="matrix-no">—</span>`}${mayHead}</td><td>${tunnel}</td></tr>`;
    }).join("");
    const span = offering.length + 3;
    // Phase 144: auto groups — the coordinator chose the head and the members from the files, the offers and this matrix.
    body.innerHTML += (latestShardGroups ?? []).filter(g => g.mode === "auto").map(g => {
      const cls = g.ready ? "pill pill-ok" : "pill pill-warn";
      const who = g.head ? `head <b>${escapeHtml(g.head)}</b> + ${escapeHtml((g.members ?? []).join(", "))}` : "not placed";
      const notes = (g.placement ?? []).map(p => `<li>${escapeHtml(p)}</li>`).join("");
      return `<tr><td colspan="${span}">auto group <b>${escapeHtml(g.name)}</b> <span class="${cls}">${g.ready ? "placed" : "waiting"}</span> · <code>${escapeHtml(g.model ?? "")}</code> · ${who}` +
        `${g.why ? ` · <span class="matrix-no">${escapeHtml(g.why)}</span>` : ""}` +
        ` <button class="secondary" data-replace-group="${escapeHtml(g.name)}" title="Forget this placement and place the group again on the matrix of now — a reload">Place again</button>` +
        `${notes ? `<ul style="margin: 4px 0 0 16px; color: var(--muted)">${notes}</ul>` : ""}</td></tr>`;
    }).join("");
    // Phase 145: in a group the admin defined, which spare stands in for whom — and when a member that came back takes its place back.
    body.innerHTML += (latestShardGroups ?? []).filter(g => g.mode !== "auto" && (g.substitutions ?? []).length > 0).map(g =>
      `<tr><td colspan="${span}">group <b>${escapeHtml(g.name)}</b> · ${g.substitutions.map(s => escapeHtml(s)).join(" · ")}</td></tr>`).join("");
    // Phase 136. The groups each head runs: the model answers under the group's name while it is "running".
    const groups = offering.flatMap(n => (n.shards.groups ?? []).map(g => ({ head: n.name, ...g })));
    // Phase 142: while a group loads, how much of each member's share the head has sent it (the head's own worker has none).
    const gib = mib => (mib / 1024).toFixed(1);
    const sentOf = (g, l) => g.state === "running" || l.sentMiB == null || !l.expectMiB ? ""
      : ` <span style="color: var(--muted)" title="sent to this member through its tunnel, of its share of the file">(${gib(Math.min(l.sentMiB, l.expectMiB))} of ${gib(l.expectMiB)} GiB sent)</span>`;
    body.innerHTML += groups.map(g => {
      const cls = g.state === "running" ? "pill pill-ok" : g.state === "failed" ? "pill pill-err" : "pill pill-warn";
      // Phase 137: which worker holds which layers, by llama.cpp's own rule over the group's split.
      const layers = (g.layers ?? []).map(l => `${escapeHtml(l.name)} ${l.count > 0 ? `${l.first}–${l.first + l.count - 1}` : "—"}${l.output ? " + output" : ""}${sentOf(g, l)}`).join(" · ");
      const mode = g.community ? ` <span class="pill pill-warn" title="clients send to it only with X-InferHub-Community: accept">community</span>` : "";
      return `<tr><td colspan="${span}">group <b>${escapeHtml(g.name)}</b>${mode} <span class="${cls}" title="${escapeHtml(g.error ?? "")}">${escapeHtml(g.state)}</span>` +
        ` · <code>${escapeHtml(g.model)}</code> · ${layers || `head ${escapeHtml(g.head)} + ${escapeHtml((g.members ?? []).join(", "))}`}${g.error ? ` · <span class="matrix-no">${escapeHtml(g.error)}</span>` : ""}</td></tr>`;
    }).join("");
    // Phase 143: a member filling its worker's cache from its own copy of a group's file — the head waits for it, then sends hashes.
    const seeds = offering.flatMap(n => (n.shards.seeds ?? []).map(s => ({ node: n.name, ...s })));
    body.innerHTML += seeds.map(s => {
      const cls = s.state === "ready" ? "pill pill-ok" : s.state === "seeding" ? "pill pill-warn" : "pill";
      const label = s.state === "ready" ? "from its own disk" : s.state === "seeding" ? "filling its cache" : "over the network";
      const amount = s.totalMiB ? ` <span style="color: var(--muted)">(${gib(s.doneMiB)} of ${gib(s.totalMiB)} GiB)</span>` : "";
      return `<tr><td colspan="${span}">${escapeHtml(s.node)} for group <b>${escapeHtml(s.group)}</b> <span class="${cls}" title="${escapeHtml(s.error ?? "")}">${label}</span>` +
        ` · <code>${escapeHtml(s.model)}</code>${amount}${s.error ? ` · <span class="matrix-no">${escapeHtml(s.error)}</span>` : ""}</td></tr>`;
    }).join("");
  };

  const renderNodes = (nodes) => {
    const tbody = document.getElementById("nodes");
    if (!nodes || nodes.length === 0) {
      tbody.innerHTML = `<tr><td colspan="12" class="empty">No nodes connected.</td></tr>`;
      return;
    }

    tbody.innerHTML = nodes.map(n => {
      const msg = rowMessages.get(n.nodeId);
      const msgHtml = msg
        ? `<div class="row-msg ${msg.isError ? "" : "info"}">${escapeHtml(msg.text)}</div>`
        : "";
      const max = n.maxConcurrency == null ? "—" : String(n.maxConcurrency);
      return `
        <tr class="${msg && msg.isError ? "row-error" : ""}">
          <td>${escapeHtml(n.name)}${msgHtml}</td>
          <td><code>${escapeHtml(n.nodeId)}</code></td>
          <td>${escapeHtml(n.ollamaEndpoint)}</td>
          <td>${statePill(n)}</td>
          <td>${n.localInFlight} / ${n.inFlight}</td>
          <td>${max}</td>
          <td>${capabilityChips(n.capabilities)}</td>
          <td>${profileCell(n)}</td>
          <td>${labelChips(n.labels)}</td>
          <td>${fmtSeconds(n.ageSeconds)} ago</td>
          <td>${lastActionCell(n)}</td>
          <td><div class="actions">${actionButtons(n)}</div></td>
        </tr>`;
    }).join("");
  };

  const renderModels = (models) => {
    const tbody = document.getElementById("models");
    if (!models || models.length === 0) {
      tbody.innerHTML = `<tr><td colspan="3" class="empty">No models reported yet.</td></tr>`;
      return;
    }
    tbody.innerHTML = models.map(m => `
      <tr>
        <td><code>${escapeHtml(m.name)}</code></td>
        <td><code>${escapeHtml(m.digest ?? "—")}</code></td>
        <td>${fmtBytes(m.size)}</td>
      </tr>
    `).join("");
  };

  const renderCollections = (vector) => {
    const tbody = document.getElementById("collections");
    if (!tbody) return;

    const provider = vector?.provider ?? "local";
    const isExternal = provider === "postgres" || provider === "qdrant";
    const badge = document.getElementById("vector-provider");
    if (badge) {
      badge.style.display = vector ? "" : "none";
      badge.textContent = provider;
      badge.className = "pill " + (isExternal ? "pill-ok" : "");
    }

    const items = vector?.collections ?? [];
    if (items.length === 0) {
      tbody.innerHTML = `<tr><td colspan="7" class="empty">Vector store disabled or no collections yet.</td></tr>`;
      return;
    }

    tbody.innerHTML = items.map(c => {
      // An external provider (postgres, qdrant) owns durability and has no node replicas — the
      // replica/placement columns and the Rebuild action don't apply, so we show em-dashes and
      // disable the button with a reason.
      const replicaCell = isExternal
        ? `<span class="empty" style="padding:0">—</span>`
        : `${c.liveReplicas} / ${c.targetReplicas} ${c.underReplicated
            ? `<span class="pill pill-warn">under-replicated</span>`
            : `<span class="pill pill-ok">at target</span>`}`;
      const chips = isExternal
        ? `<span class="empty" style="padding:0">— ${escapeHtml(provider)}-backed</span>`
        : (c.replicaNodes && c.replicaNodes.length > 0)
          ? `<div class="replica-list">${c.replicaNodes.map(n =>
              `<span class="replica-chip">${escapeHtml(n)}</span>`).join("")}</div>`
          : `<span class="empty" style="padding:0">— hub-local only</span>`;
      const safeName = encodeURIComponent(c.name);
      const rebuildBtn = isExternal
        ? `<button data-vaction="rebuild" data-collection="${safeName}" disabled title="Not applicable when VectorStore:Provider=${provider} — the store owns durability">Rebuild</button>`
        : `<button data-vaction="rebuild" data-collection="${safeName}">Rebuild</button>`;
      return `
        <tr>
          <td><code>${escapeHtml(c.name)}</code></td>
          <td>${c.dimension}</td>
          <td>${escapeHtml(c.distance)}</td>
          <td>${c.recordCount}</td>
          <td>${replicaCell}</td>
          <td>${chips}</td>
          <td><div class="actions">
            ${rebuildBtn}
          </div></td>
        </tr>`;
    }).join("");
  };

  const kindClass = (kind) => {
    if (kind === "vector.replica.lost" || kind === "vector.heal.started") return "warn";
    if (kind === "vector.collection.dropped") return "err";
    return "ok";
  };

  const summarizeVectorEvent = (ev) => {
    const collection = ev.collection ? `<code>${escapeHtml(ev.collection)}</code>` : "";
    const d = ev.data ?? {};
    switch (ev.kind) {
      case "vector.collection.created":
        return `${collection} created (dim=${d.dimension ?? "?"}, ${escapeHtml(d.distance ?? "?")})`;
      case "vector.collection.dropped":
        return `${collection} dropped`;
      case "vector.replica.assigned":
        return `${collection} replica assigned to <code>${escapeHtml(d.nodeId ?? d.connectionId ?? "?")}</code> · ${d.records ?? 0} records`;
      case "vector.replica.lost":
        return `${collection} replica lost on <code>${escapeHtml(d.connectionId ?? "?")}</code>${d.reason ? ` (${escapeHtml(d.reason)})` : ""}`;
      case "vector.heal.started":
        return `${collection} heal started · reason=${escapeHtml(d.reason ?? "under-target")}`;
      case "vector.heal.completed":
        return `${collection} heal complete · ${d.before ?? 0}→${d.after ?? 0} replicas`;
      default:
        return `${collection} ${escapeHtml(ev.kind)}`;
    }
  };

  const renderVectorFeed = () => {
    const el = document.getElementById("vector-feed");
    if (!el) return;
    if (vectorFeed.length === 0) {
      el.innerHTML = `<div class="empty">No vector activity yet.</div>`;
      return;
    }
    el.innerHTML = vectorFeed.map(ev => `
      <div class="feed-row">
        <span class="feed-time">${escapeHtml(new Date(ev.atUtc).toLocaleTimeString())}</span>
        <span class="feed-kind ${kindClass(ev.kind)}">${escapeHtml(ev.kind.replace(/^vector\./, ""))}</span>
        <span class="feed-body">${summarizeVectorEvent(ev)}</span>
      </div>
    `).join("");
  };

  const pushVectorEvent = (ev) => {
    vectorFeed.unshift(ev);
    if (vectorFeed.length > VECTOR_FEED_MAX) vectorFeed.length = VECTOR_FEED_MAX;
    renderVectorFeed();
  };

  // ------------------------------------------------- capabilities, tools, corpora (phases 40–45)
  //
  // All three read /api/status, which the console already polls, and none of them asks the fleet
  // anything: what a node reports is what is shown, and the "reported" column is how stale it is.

  const emptyRow = (id, columns, text) => {
    document.getElementById(id).innerHTML =
      `<tr><td colspan="${columns}" class="empty">${escapeHtml(text)}</td></tr>`;
  };

  // Node × capability. The routed truth, not the declared one: these are the resolved capabilities
  // /api/status reports, so a node that declared nothing shows chat + embed (phase-40 D1).
  const renderCapabilityMatrix = (status) => {
    const host = document.getElementById("capability-matrix");
    if (!host) return;

    const nodes = status?.nodes ?? [];
    const kinds = [...new Set([
      ...(status?.capabilities ?? []).map(c => c.capability),
      ...nodes.flatMap(n => n.capabilities ?? [])
    ])].sort();

    if (nodes.length === 0 || kinds.length === 0) {
      host.innerHTML = `<div class="empty">No node declares a capability yet.</div>`;
      return;
    }

    const models = new Map((status?.capabilities ?? []).map(c => [c.capability, c.models ?? []]));

    const head = `<tr><th>Node</th>${kinds.map(k =>
      `<th class="matrix-cell">${escapeHtml(k)}</th>`).join("")}</tr>`;

    const body = nodes.map(n => {
      const has = new Set(n.capabilities ?? []);
      return `<tr><td>${escapeHtml(n.name)} <code>${escapeHtml(n.nodeId)}</code></td>${kinds.map(k =>
        `<td class="matrix-cell ${has.has(k) ? "matrix-yes" : "matrix-no"}">${has.has(k) ? "●" : "·"}</td>`
      ).join("")}</tr>`;
    }).join("");

    // The fleet row is the answer to "will this request find a node at all" — a capability with
    // zero nodes is a 503 with a Retry-After (phase-40 D4), not a 404, and this is where you see it.
    const totals = `<tr><td class="meta">fleet · models</td>${kinds.map(k => {
      const list = models.get(k) ?? [];
      const count = nodes.filter(n => (n.capabilities ?? []).includes(k)).length;
      return `<td class="matrix-cell" title="${escapeHtml(list.join(", "))}">${count} node${count === 1 ? "" : "s"}` +
        `<br><span class="meta">${list.length} model${list.length === 1 ? "" : "s"}</span></td>`;
    }).join("")}</tr>`;

    host.innerHTML = `<table><thead>${head}</thead><tbody>${body}${totals}</tbody></table>`;
  };

  // ------------------------------------------------------ cloud providers (phases 61–66)
  //
  // Phase 66, D1/D2. Everything here comes off /api/status, and the legacy `Fallback:` upstream is
  // synthesized into a row rather than added to the payload: the payload leaves it out so a hub
  // that never wrote a `Providers:` block keeps the v3.28 shape byte for byte (61 D2, 65 D5), while
  // a human asking "who can my prompts reach" is owed both halves of the answer.
  const legacyProviderRow = (fallback) => {
    if (!fallback?.enabled) return null;
    return {
      id: "fallback",
      type: "openai-compatible",
      policy: fallback.trigger ?? "no-node",
      // The legacy block has never reported one and is not gaining a key for this panel — a new
      // field on `fallback` would land in the payload of every deployment that changed nothing,
      // which is the invariant this whole track has kept. The dash says so in its tooltip.
      credential: null,
      mappedModels: fallback.mappedModels ?? [],
      dispatched: fallback.dispatched ?? 0,
      failed: null,
      lastModel: fallback.lastModel,
      lastAtUtc: fallback.lastAtUtc,
      lastError: null,
      lastErrorAtUtc: null,
      legacy: true
    };
  };

  // `prefer` and `only` mean prompts leave before the fleet is asked at all, so they are the two
  // that read as a state rather than a setting.
  const policyPill = (policy) => {
    const cls = policy === "only" || policy === "prefer" ? "pill-warn" : "pill-muted";
    return `<span class="pill ${cls}">${escapeHtml(policy ?? "no-node")}</span>`;
  };

  const renderProviders = (status) => {
    const tbody = document.getElementById("providers");
    if (!tbody) return;

    const legacy = legacyProviderRow(status?.fallback);
    const rows = [...(status?.providers ?? []), ...(legacy ? [legacy] : [])];

    if (rows.length === 0) {
      // D1. The sentence is the feature: this is the only panel on the page that stays visible to
      // say nothing is configured.
      emptyRow("providers", 8, "No cloud provider is configured — nothing leaves your machines.");
      return;
    }

    tbody.innerHTML = rows.map(p => {
      const overrides = Object.entries(p.modelPolicies ?? {})
        .map(([model, policy]) => `<span class="label-chip" title="${escapeHtml(model)} overrides this provider's policy">${escapeHtml(model)} · ${escapeHtml(policy)}</span>`)
        .join("");
      const models = (p.mappedModels ?? []).length
        ? `<div class="replica-list">${(p.mappedModels ?? []).map(m =>
            `<span class="replica-chip">${escapeHtml(m)}</span>`).join("")}</div>`
        : `<span class="matrix-no">—</span>`;
      const credential = p.credential === null || p.credential === undefined
        ? `<span class="matrix-no" title="the Fallback: section does not report this — write a Providers: block to see it">—</span>`
        : p.credential === "absent"
          ? `<span class="pill pill-warn">absent</span>`
          // Phase 103: a chatgpt provider's credential is a sign-in, reported as its state.
          : p.credential === "signed-out" || p.credential === "no-plan-usage"
            ? `<span class="pill pill-warn">${escapeHtml(p.credential)}</span>`
            : `<span class="matrix-yes">${escapeHtml(p.credential === "signed-in" ? "signed in" : "configured")}</span>`;
      // The vendor's own sentence, which is the whole reason to open this panel: a 401 that says
      // "incorrect API key" ends the investigation the 502 in front of a user started.
      const last = p.lastError
        ? `<span class="why">${escapeHtml(p.lastError)}</span> <span class="meta">${escapeHtml(fmtRelativeAge(p.lastErrorAtUtc))}</span>`
        : p.lastModel
          ? `<code>${escapeHtml(p.lastModel)}</code> <span class="meta">${escapeHtml(fmtRelativeAge(p.lastAtUtc))}</span>`
          : `<span class="matrix-no">—</span>`;

      return `
        <tr class="${p.failed ? "row-error" : ""}">
          <td><code>${escapeHtml(p.id)}</code>${p.legacy ? ` <span class="pill pill-muted" title="projected from the Fallback: section — it still works, and Policy, per-model policies and discovery need a Providers: block">legacy</span>` : ""}</td>
          <td>${escapeHtml(p.type ?? "—")}</td>
          <td>${policyPill(p.policy)}${overrides}</td>
          <td>${credential}</td>
          <td>${models}</td>
          <td>${fmtInt(p.dispatched ?? 0)}</td>
          <td>${p.failed === null || p.failed === undefined ? `<span class="matrix-no">—</span>` : p.failed ? `<span class="pill pill-err">${fmtInt(p.failed)}</span>` : "0"}</td>
          <td>${last}</td>
        </tr>`;
    }).join("");
  };

  // ------------------------------------------------------ ChatGPT sign-in (phase 103)
  //
  // Only for a `Type: chatgpt` provider. The panel never holds a token: it shows the account's state from
  // /api/admin/chatgpt/{id}, and "Continue with ChatGPT" creates a one-time pairing code for the sign-in
  // helper, which runs on THIS computer (a 127.0.0.1 callback reaches the browser's machine, not the hub).
  let chatGptLoadedFor = null;

  const chatGptProviderIds = (status) =>
    (status?.providers ?? []).filter(p => p.type === "chatgpt").map(p => p.id);

  const selectedChatGpt = () => document.getElementById("cg-provider")?.value || null;

  // A read the page makes on its own never prompts — the panel says what it needs instead. Only a
  // button the operator pressed asks for the admin key, as every other action on this page does.
  const chatGptCall = async (method, path, body, interactive = true) => {
    if (interactive && !adminKey && !promptForKey("Admin key required for ChatGPT sign-in.")) {
      throw new Error("admin key not provided");
    }
    const res = await fetch(`/api/admin/chatgpt/${path}`, {
      method,
      headers: adminHeaders(body === undefined ? undefined : { "Content-Type": "application/json" }),
      body: body === undefined ? undefined : JSON.stringify(body)
    });
    if (res.status === 401) {
      if (!interactive) throw new Error("the admin key is needed to read this panel — set it at the top of the page, then Refresh");
      if (!promptForKey("Admin key rejected.")) throw new Error("admin key rejected");
      return chatGptCall(method, path, body);
    }
    const payload = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(payload.error ?? `HTTP ${res.status}`);
    return payload;
  };

  const renderChatGpt = (status) => {
    const section = document.getElementById("chatgpt-section");
    const select = document.getElementById("cg-provider");
    if (!section || !select) return;

    const ids = chatGptProviderIds(status);
    section.style.display = ids.length ? "" : "none";
    if (!ids.length) return;

    const current = [...select.options].map(o => o.value).join(",");
    if (current !== ids.join(",")) {
      const prev = select.value;
      select.innerHTML = ids.map(id => `<option value="${escapeHtml(id)}">${escapeHtml(id)}</option>`).join("");
      if (ids.includes(prev)) select.value = prev;
    }

    // Detail is fetched on demand, not on every poll: it asks OpenAI for the model list.
    if (chatGptLoadedFor !== select.value) {
      chatGptLoadedFor = select.value;
      loadChatGpt(false).catch(err => {
        const box = document.getElementById("cg-account");
        if (box) box.innerHTML = `<span class="why">${escapeHtml(err.message)}</span>`;
      });
    }
  };

  const loadChatGpt = async (interactive = true) => {
    const id = selectedChatGpt();
    if (!id) return;
    const detail = await chatGptCall("GET", encodeURIComponent(id), undefined, interactive);
    const account = detail.account ?? {};
    const box = document.getElementById("cg-account");

    const state = !account.signedIn
      ? `<span class="pill pill-muted">signed out</span>`
      : account.planUsage
        ? `<span class="pill pill-ok">signed in</span>`
        : `<span class="pill pill-warn">signed in · plan usage not granted</span>`;
    const who = account.email ? ` as <code>${escapeHtml(account.email)}</code>` : "";
    const paused = account.usagePausedUntilUtc
      ? ` <span class="pill pill-err" title="${escapeHtml(account.usagePauseReason ?? "")}">usage limit · paused until ${escapeHtml(new Date(account.usagePausedUntilUtc).toLocaleTimeString())}</span>`
      : "";
    const error = account.lastError ? `<div class="why">${escapeHtml(account.lastError)}</div>` : "";
    const noPlan = account.signedIn && !account.planUsage
      ? `<div class="why">This account did not grant <code>chatgpt.tokens.use.direct</code>, so this provider refuses inference — nothing is sent to a billable API instead. Reconnect and allow ChatGPT plan usage.</div>`
      : "";
    box.innerHTML = `${state}${who}${paused} <span class="meta">host <code>${escapeHtml(detail.hostId ?? "—")}</code></span>${noPlan}${error}`;

    document.getElementById("cg-connect").textContent = account.signedIn ? "Reconnect" : "Continue with ChatGPT";
    document.getElementById("cg-disconnect").disabled = !account.signedIn;

    const modelSelect = document.getElementById("cg-model");
    const models = detail.models ?? [];
    modelSelect.innerHTML = `<option value="">— none —</option>` + models.map(m =>
      `<option value="${escapeHtml(m.slug)}">${escapeHtml(m.displayName)} (${escapeHtml(m.slug)})</option>`).join("");
    modelSelect.value = account.selectedModel ?? "";
    modelSelect.disabled = models.length === 0;
    document.getElementById("cg-model-save").disabled = models.length === 0;

    const mapped = (detail.mappedModels ?? []).map(m => `<code>${escapeHtml(m.model)}</code> → <code>${escapeHtml(m.upstream)}</code>`).join(", ");
    document.getElementById("cg-models-note").innerHTML =
      (detail.modelsError ? `<span class="why">${escapeHtml(detail.modelsError)}</span> ` : "")
      + (models.length ? `${models.length} model${models.length === 1 ? "" : "s"} available to this account. ` : account.signedIn ? "" : "Sign in to see this account's models. ")
      + (mapped ? `Mapped here: ${mapped}.` : "This provider maps no model yet — add one to its ModelMap.");

    const regs = account.registrations ?? [];
    const tbody = document.getElementById("cg-registrations");
    tbody.innerHTML = regs.length === 0
      ? `<tr><td colspan="4" class="empty">No ChatGPT account is registered on this coordinator yet.</td></tr>`
      : regs.map(r => `
        <tr>
          <td><code>${escapeHtml(r.email ?? r.id)}</code>${r.active ? ` <span class="pill pill-ok">active</span>` : ""}</td>
          <td>${r.signedIn ? `<span class="matrix-yes">yes</span>` : `<span class="matrix-no">no</span>`}</td>
          <td>${r.planUsage ? `<span class="matrix-yes">granted</span>` : `<span class="matrix-no">—</span>`}</td>
          <td>
            ${r.active ? "" : `<button data-cg-activate="${escapeHtml(r.id)}">Use</button>`}
            <button data-cg-reconnect="${escapeHtml(r.id)}">Reconnect</button>
          </td>
        </tr>`).join("");
  };

  const startChatGptPairing = async (body) => {
    const id = selectedChatGpt();
    if (!id) return;
    const pairing = await chatGptCall("POST", `${encodeURIComponent(id)}/pairing`, body);
    const hub = window.location.origin;
    const box = document.getElementById("cg-pairing");
    box.style.display = "";
    box.innerHTML = `
      <div class="meta">On <b>this</b> computer, run the sign-in helper and paste the code when it asks. It opens your browser,
      listens on <code>http://127.0.0.1:1234/auth/callback</code> (or the next free port), and hands the session to this coordinator.
      The code works once and expires at ${escapeHtml(new Date(pairing.expiresAtUtc).toLocaleTimeString())}.</div>
      <pre style="white-space:pre-wrap;margin:8px 0">inferhub-signin --hub ${escapeHtml(hub)}</pre>
      <div class="meta">Pairing code: <code id="cg-code">${escapeHtml(pairing.code)}</code> <button id="cg-copy">Copy</button></div>`;
    document.getElementById("cg-copy")?.addEventListener("click", () => {
      navigator.clipboard?.writeText(pairing.code).then(() => toast("Copied", "Pairing code copied", "ok")).catch(() => {});
    });
  };

  // Phase 124. The relay's supply — models this hub fetched or imported once, answered to its sealed nodes
  // without asking the upstream. Read when relay.supply first appears on /api/status, and while a job runs.
  let supplyLoaded = false;
  let supplyTimer = null;

  const supplyCall = async (method, path, body, interactive = true) => {
    if (interactive && !adminKey && !promptForKey("Admin key required to manage the supply.")) {
      throw new Error("admin key not provided");
    }
    const res = await fetch(`/api/admin/supply${path}`, {
      method,
      headers: adminHeaders(body === undefined ? undefined : { "Content-Type": "application/json" }),
      body: body === undefined ? undefined : JSON.stringify(body)
    });
    if (res.status === 401) {
      if (!interactive) throw new Error("the admin key is needed to read this panel — set it at the top of the page, then Refresh");
      if (!promptForKey("Admin key rejected.")) throw new Error("admin key rejected");
      return supplyCall(method, path, body);
    }
    const payload = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(payload.error ?? `HTTP ${res.status}`);
    return payload;
  };

  const loadSupply = async (interactive = true) => {
    const s = await supplyCall("GET", "", undefined, interactive);
    const only = s.only
      ? `<span class="pill pill-warn" title="Relay:Supply:Only — a sealed node gets nothing that is not supplied here">only</span> `
      : "";
    const relayOff = s.relay ? "" : `<span class="why">Relay:Enabled is false — no node reaches any of this until it is on.</span> `;
    document.getElementById("sp-note").innerHTML =
      `${only}${relayOff}<span class="meta">${escapeHtml(fmtBytes(s.bytes ?? 0))} in <code>${escapeHtml(s.directory)}</code> · imports read <code>${escapeHtml(s.importDirectory)}</code></span>`;

    const rows = (s.models ?? []).map(m => `<tr>
      <td>${escapeHtml(m.kind)}</td>
      <td><code>${escapeHtml(m.name)}</code></td>
      <td>${escapeHtml(m.revision ?? "")}${m.commit ? ` <span class="meta">${escapeHtml(m.commit.slice(0, 10))}</span>` : ""}</td>
      <td>${m.files}</td>
      <td>${escapeHtml(fmtBytes(m.bytes))}</td>
      <td>${escapeHtml(m.source)} <span class="meta">${escapeHtml(m.from)}</span></td>
      <td>${escapeHtml(new Date(m.suppliedUtc).toLocaleString())}</td>
      <td><button data-supply-remove="${escapeHtml(m.id)}">Remove</button></td></tr>`);
    document.getElementById("sp-models").innerHTML = rows.join("") || `<tr><td colspan="8" class="meta">Nothing supplied yet.</td></tr>`;

    document.getElementById("sp-jobs").innerHTML = (s.jobs ?? []).slice(0, 8).map(j => {
      const pct = j.totalBytes ? Math.floor(100 * j.doneBytes / j.totalBytes) : 0;
      const state = j.state === "running" ? `<span class="pill">${pct}%</span>`
        : j.state === "done" ? `<span class="pill pill-ok">done</span>` : `<span class="pill pill-err">failed</span>`;
      const notes = (j.notes ?? []).length ? ` <span class="meta">${escapeHtml(j.notes.join("; "))}</span>` : "";
      return `<div>${state} ${escapeHtml(j.action)} <code>${escapeHtml(j.name)}</code>${j.error ? ` <span class="why">${escapeHtml(j.error)}</span>` : ""}${notes}</div>`;
    }).join("");

    clearTimeout(supplyTimer);
    if ((s.jobs ?? []).some(j => j.state === "running")) {
      supplyTimer = setTimeout(() => loadSupply(false).catch(() => {}), 2000);
    }
  };

  const renderSupply = (status) => {
    const section = document.getElementById("supply-section");
    if (!section) return;
    const on = !!status?.relay?.supply;
    section.style.display = on ? "" : "none";
    if (on && !supplyLoaded) {
      supplyLoaded = true;
      loadSupply(false).catch(err => {
        document.getElementById("sp-note").innerHTML = `<span class="why">${escapeHtml(err.message)}</span>`;
      });
    }
  };

  const supplyStart = (path, body) => supplyCall("POST", path, body)
    .then(job => { toast("Supply", `${job.action} ${job.name} started`, "ok"); return loadSupply(); })
    .catch(err => toast("Supply", err.message, "err"));

  const supplyValue = (id) => document.getElementById(id)?.value.trim() ?? "";

  document.getElementById("sp-refresh")?.addEventListener("click", () => loadSupply().catch(err => toast("Supply", err.message, "err")));
  document.getElementById("sp-ollama-go")?.addEventListener("click", () => {
    if (supplyValue("sp-ollama")) supplyStart("", { ollama: supplyValue("sp-ollama") });
  });
  document.getElementById("sp-hf-go")?.addEventListener("click", () => {
    if (!supplyValue("sp-hf")) return;
    const include = supplyValue("sp-hf-include").split(",").map(p => p.trim()).filter(Boolean);
    supplyStart("", { huggingFace: supplyValue("sp-hf"), revision: supplyValue("sp-hf-rev") || null, include });
  });
  // Phase 151: a node release, which sealed nodes with Update:Source=coordinator update from.
  document.getElementById("sp-release-go")?.addEventListener("click", () => {
    if (supplyValue("sp-release")) supplyStart("", { release: supplyValue("sp-release") });
  });
  document.getElementById("sp-import-go")?.addEventListener("click", () =>
    supplyStart("/import", { path: supplyValue("sp-import"), name: supplyValue("sp-import-name") || null }));
  document.getElementById("sp-models")?.addEventListener("click", (e) => {
    const id = e.target?.dataset?.supplyRemove;
    if (!id || !confirm(`Remove ${id} from the supply? A sealed node cannot pull it until it is supplied again.`)) return;
    supplyCall("DELETE", `/${encodeURIComponent(id)}`).then(() => loadSupply()).catch(err => toast("Supply", err.message, "err"));
  });

  document.getElementById("cg-provider")?.addEventListener("change", () => {
    chatGptLoadedFor = null;
    document.getElementById("cg-pairing").style.display = "none";
    renderChatGpt(latestStatus);
  });
  document.getElementById("cg-refresh")?.addEventListener("click", () => loadChatGpt().catch(err => toast("ChatGPT", err.message, "err")));
  document.getElementById("cg-connect")?.addEventListener("click", () =>
    startChatGptPairing({}).catch(err => toast("ChatGPT", err.message, "err")));
  document.getElementById("cg-add")?.addEventListener("click", () =>
    startChatGptPairing({ newAccount: true }).catch(err => toast("ChatGPT", err.message, "err")));
  document.getElementById("cg-disconnect")?.addEventListener("click", async () => {
    const id = selectedChatGpt();
    if (!id || !confirm(`Sign provider '${id}' out of ChatGPT? Its requests stop until somebody signs in again.`)) return;
    try {
      const result = await chatGptCall("POST", `${encodeURIComponent(id)}/disconnect`, {});
      toast("ChatGPT", result.note, result.revoked ? "ok" : "err");
      await loadChatGpt();
    } catch (err) { toast("ChatGPT", err.message, "err"); }
  });
  document.getElementById("cg-model-save")?.addEventListener("click", async () => {
    const id = selectedChatGpt();
    if (!id) return;
    try {
      await chatGptCall("PUT", `${encodeURIComponent(id)}/model`, { model: document.getElementById("cg-model").value || null });
      toast("ChatGPT", "Model saved", "ok");
      await loadChatGpt();
    } catch (err) { toast("ChatGPT", err.message, "err"); }
  });
  document.getElementById("cg-registrations")?.addEventListener("click", async (event) => {
    const activate = event.target.closest("[data-cg-activate]")?.dataset.cgActivate;
    const reconnect = event.target.closest("[data-cg-reconnect]")?.dataset.cgReconnect;
    const id = selectedChatGpt();
    try {
      if (activate) {
        await chatGptCall("POST", `${encodeURIComponent(id)}/activate`, { account: activate });
        await loadChatGpt();
      } else if (reconnect) {
        await startChatGptPairing({ account: reconnect });
      }
    } catch (err) { toast("ChatGPT", err.message, "err"); }
  });

  // A pool inside its restart budget is still "running" — it has not given up, and saying it had
  // would be wrong. But it holds no worker and the most recent thing that happened to it was a
  // failure, so it will fail every request it is declared for: a green pill there is the lie this
  // panel exists to stop telling.
  const toolIsDegraded = (tool) => tool.state === "running" && Boolean(tool.lastError) && tool.workers === 0;

  const toolStatePill = (tool) => {
    const cls = tool.state === "running" ? (toolIsDegraded(tool) ? "pill-warn" : "pill-ok")
      : tool.state === "suspended" ? "pill-warn"
        : tool.state === "not-allowed" ? "pill-muted" : "pill-err";
    const label = toolIsDegraded(tool) ? "running · no worker" : tool.state;
    return `<span class="pill ${cls}">${escapeHtml(label)}</span>`;
  };

  const renderTools = (status) => {
    const tbody = document.getElementById("tools");
    if (!tbody) return;

    const rows = (status?.nodes ?? [])
      .filter(n => n.tools && n.tools.enabled)
      .flatMap(n => (n.tools.tools ?? []).map(t => ({ node: n, tool: t, atUtc: n.tools.atUtc })));

    if (rows.length === 0) {
      emptyRow("tools", 9, "No node reports a tool runtime. Tools:Enabled defaults to false.");
      return;
    }

    tbody.innerHTML = rows.map(({ node, tool, atUtc }) => {
      const caps = (tool.capabilities ?? []).map(c =>
        `<span class="label-chip">${escapeHtml(c.kind)}${c.models && c.models.length ? ` ·&nbsp;${c.models.length}` : ""}</span>`).join("");
      // Not allowed is not broken. Saying so in the row is the difference between "add the id to
      // Tools:Allowed" and an afternoon reading node logs (phase-41 D2).
      const why = tool.state === "not-allowed"
        ? `<span class="why">loaded from the manifest directory, not named in <code>Tools:Allowed</code></span>`
        : tool.lastError
          ? `<span class="why">${escapeHtml(tool.lastError)}</span>`
          : `<span class="matrix-no">—</span>`;
      return `
        <tr class="${tool.state === "stopped" ? "row-error" : ""}">
          <td>${escapeHtml(node.name)}</td>
          <td><code>${escapeHtml(tool.id)}</code></td>
          <td>${tool.allowed ? `<span class="matrix-yes">yes</span>` : `<span class="matrix-no">no</span>`}</td>
          <td>${toolStatePill(tool)}</td>
          <td>${caps || `<span class="matrix-no">—</span>`}</td>
          <td>${tool.busy} busy / ${tool.workers} warm / ${tool.maxWorkers} max</td>
          <td>${tool.requests}${tool.failures ? ` <span class="pill pill-err">${tool.failures} failed</span>` : ""}</td>
          <td>${why}</td>
          <td>${escapeHtml(fmtRelativeAge(atUtc))}</td>
        </tr>`;
    }).join("");
  };

  // ------------------------------------------------------------------ provider limits (phase 106)

  const QUOTA_POLL_MS = 30000;
  let quotaPollHandle = null;

  const quotaPill = (level) => {
    const cls = level === "ok" ? "pill-ok" : level === "warn" ? "pill-warn" : level === "limit" ? "pill-err" : "pill-muted";
    const text = level === "limit" ? "at limit" : level === "unknown" ? "no data yet" : level;
    return `<span class="pill ${cls}">${escapeHtml(text)}</span>`;
  };

  const quotaWhen = (iso) => {
    if (!iso) return "";
    const at = new Date(iso);
    const minutes = Math.round((at - Date.now()) / 60000);
    if (minutes <= 0) return "now";
    if (minutes < 90) return `in ${minutes} min`;
    if (minutes < 48 * 60) return `in ${Math.round(minutes / 60)} h`;
    return at.toLocaleString();
  };

  const quotaBar = (percent, warnAt) => {
    const p = Math.max(0, Math.min(100, Number(percent) || 0));
    const cls = p >= 100 ? "pill-err" : p >= warnAt ? "pill-warn" : "pill-ok";
    return `<span class="quota-bar"><span class="${cls}" style="width:${p}%"></span></span>`;
  };

  const quotaWindowCell = (w, warnAt) => w
    ? `${quotaBar(w.usedPercent, warnAt)} <strong>${w.usedPercent}%</strong>`
      + (w.resetsAtUtc ? `<div class="meta">resets ${escapeHtml(quotaWhen(w.resetsAtUtc))}</div>` : "")
      + `<div class="meta">${w.source === "headers" ? "from a response" : "from the usage endpoint"} · ${escapeHtml(new Date(w.atUtc).toLocaleTimeString())}</div>`
    : `<span class="matrix-no">—</span>`;

  const quotaMoney = (v) => v === null || v === undefined ? "?" : `$${Number(v).toFixed(2)}`;

  const quotaBilling = (b) => {
    if (!b) return `<span class="matrix-no">—</span>`;
    const hasPercent = b.usedPercent !== null && b.usedPercent !== undefined;
    const head = b.budgetUsd
      ? `${quotaBar(b.usedPercent ?? 0, b.warnPercent)} <strong>${quotaMoney(b.spentUsd)}</strong> of ${quotaMoney(b.budgetUsd)}${hasPercent ? ` (${b.usedPercent}%)` : ""}`
      : `<strong>${quotaMoney(b.spentUsd)}</strong> spent`;
    const source = b.spendSource ? ` · ${escapeHtml(b.spendSource)}` : "";
    const error = b.error ? `<div class="why">${escapeHtml(b.error)}</div>` : "";
    return `${head}<div class="meta">${escapeHtml(b.period)}${b.budgetSource === "vendor" ? " · the key's own limit" : ""}${source}</div>${error}`;
  };

  const quotaRows = (where, providers, warnAt) => providers.map(q => {
    const windows = q.windows ?? [];
    const five = windows.find(w => w.kind === "plan" && w.windowMinutes === 300)
      ?? windows.find(w => w.kind === "plan" && w.name === "primary");
    const weekly = windows.find(w => w.kind === "plan" && w.windowMinutes === 10080)
      ?? windows.find(w => w.kind === "plan" && w.name === "secondary");
    const others = windows.filter(w => w !== five && w !== weekly);
    const rateCell = others.length
      ? others.map(w => `<div>${escapeHtml(w.name)} ${quotaBar(w.usedPercent, warnAt)} ${w.usedPercent}%`
        + (w.remaining !== null && w.remaining !== undefined ? ` <span class="meta">(${w.remaining} left)</span>` : "")
        + `</div>`).join("")
      : `<span class="matrix-no">—</span>`;
    const notes = [
      q.limitReached ? `<div class="why"><strong>${escapeHtml(q.limitReached)}</strong>${q.retryAtUtc ? ` — retry ${escapeHtml(quotaWhen(q.retryAtUtc))}` : ""}</div>` : "",
      q.note ? `<div class="meta">${escapeHtml(q.note)}</div>` : ""
    ].join("");
    return `
      <tr class="${q.level === "limit" ? "row-error" : ""}">
        <td>${where}</td>
        <td><code>${escapeHtml(q.subject)}</code> <span class="meta">${escapeHtml(q.type)}${q.plan ? ` · ${escapeHtml(q.plan)}` : ""}</span></td>
        <td>${quotaPill(q.level)}</td>
        <td>${quotaWindowCell(five, warnAt)}</td>
        <td>${quotaWindowCell(weekly, warnAt)}</td>
        <td>${rateCell}</td>
        <td>${quotaBilling(q.billing)}</td>
        <td>${notes || `<span class="matrix-no">—</span>`}</td>
      </tr>`;
  }).join("");

  const renderQuota = (data) => {
    const tbody = document.getElementById("quota");
    if (!tbody) return;
    const warnAt = data.warnPercent ?? 80;
    const rows = quotaRows("Coordinator", data.coordinator ?? [], warnAt)
      + (data.nodes ?? []).map(n => quotaRows(`Node <strong>${escapeHtml(n.name)}</strong>`, n.providers ?? [], warnAt)).join("");
    if (!rows) {
      emptyRow("quota", 8, "No cloud provider is configured on the coordinator or on any node.");
    } else {
      tbody.innerHTML = rows;
    }
    const meta = document.getElementById("quota-meta");
    if (meta) {
      meta.textContent = `refreshed every ${data.refreshSeconds}s`
        + (data.lastRefreshUtc ? ` · coordinator last asked ${new Date(data.lastRefreshUtc).toLocaleTimeString()}` : "");
    }
  };

  // Admin-only, like every /api/admin read; a page with no key yet simply shows nothing here.
  const loadQuota = async (refresh = false) => {
    const res = await fetch(refresh ? "/api/admin/quota/refresh" : "/api/admin/quota", {
      method: refresh ? "POST" : "GET",
      headers: adminHeaders()
    });
    if (!res.ok) {
      if (refresh) throw new Error(`HTTP ${res.status}`);
      return;
    }
    renderQuota(await res.json());
  };

  document.getElementById("quota-refresh")?.addEventListener("click", () =>
    loadQuota(true).catch(err => toast("Provider limits", err.message, "err")));

  // ------------------------------------------------------------------ model aliases (phase 171)

  const aliasSource = (source) => {
    const cls = !source ? "pill-err" : source === "unavailable" ? "pill-warn" : "pill-ok";
    return `<span class="pill ${cls}">${escapeHtml(source ?? "nowhere")}</span>`;
  };

  const loadAliases = async () => {
    const res = await fetch("/api/admin/model-aliases", { headers: adminHeaders() });
    if (!res.ok) return;
    const rows = (await res.json()).aliases ?? [];
    document.getElementById("aliases-section").hidden = rows.length === 0;
    document.getElementById("aliases").innerHTML = rows.map(a => `
      <tr>
        <td><code>${escapeHtml(a.name)}</code></td>
        <td>${a.models.map(m => `<div><code>${escapeHtml(m.model)}</code> ${aliasSource(m.source)}</div>`).join("")}</td>
        <td>${a.isAModel ? "itself — a model has this name"
          : a.answeredBy ? `<code>${escapeHtml(a.answeredBy)}</code>`
            : `<span class="pill pill-err">nothing can now</span>`}</td>
      </tr>`).join("");
  };

  // ------------------------------------------------------------------ text jobs (phase 150)

  const jobPill = (status) => {
    const cls = status === "succeeded" ? "pill-ok"
      : status === "running" ? "pill-warn"
        : status === "queued" ? "pill-muted"
          : status === "cancelled" ? "pill-muted" : "pill-err";
    return `<span class="pill ${cls}">${escapeHtml(status)}</span>`;
  };

  const jobSeconds = (job) => {
    const end = job.completedAt ? new Date(job.completedAt) : new Date();
    const s = Math.max(0, Math.round((end - new Date(job.createdAt)) / 1000));
    return s >= 60 ? `${Math.floor(s / 60)}m ${s % 60}s` : `${s}s`;
  };

  // A group that is still loading says how far each member is; a running answer says pieces and speed.
  const jobProgress = (job) => {
    const members = job.group?.members ?? [];
    const expect = members.reduce((sum, m) => sum + (m.expectMiB ?? 0), 0);
    if (job.stage !== "generating" && job.stage !== "done" && expect > 0) {
      const sent = members.reduce((sum, m) => sum + Math.min(m.sentMiB ?? 0, m.expectMiB ?? 0), 0);
      return `group ${escapeHtml(job.group.state ?? "")}: ${Math.round(100 * sent / expect)}% loaded`;
    }
    const count = job.tokens ?? job.pieces ?? 0;
    const speed = job.tokensPerSecond ? ` · ${job.tokensPerSecond}/s` : "";
    return count > 0 ? `${count} ${job.tokens ? "tokens" : "pieces"}${speed}` : "—";
  };

  const renderJobs = (data) => {
    const tbody = document.getElementById("jobs");
    if (!tbody) return;
    const jobs = data.jobs ?? [];
    if (jobs.length === 0) {
      emptyRow("jobs", 8, data.enabled === false
        ? "Jobs are off on this hub (Jobs:Enabled)."
        : "No jobs. A client submits one with POST /api/jobs and follows it by id.");
    } else {
      tbody.innerHTML = jobs.map(job => `
        <tr class="${job.status === "failed" ? "row-error" : ""}">
          <td><code>${escapeHtml(String(job.id).slice(0, 8))}</code></td>
          <td>${escapeHtml(job.client ?? "")}</td>
          <td><code>${escapeHtml(job.model)}</code></td>
          <td>${jobPill(job.status)}</td>
          <td>${escapeHtml(job.stage)}${job.detail ? `<div class="why">${escapeHtml(job.detail)}</div>` : ""}${job.error ? `<div class="why">${escapeHtml(job.error.message ?? "")}</div>` : ""}</td>
          <td>${escapeHtml(job.node?.name ?? job.servedBy ?? "—")}</td>
          <td>${jobProgress(job)}</td>
          <td>${jobSeconds(job)}</td>
        </tr>`).join("");
    }
    const meta = document.getElementById("jobs-meta");
    if (meta) {
      meta.textContent = `${data.queued ?? 0} waiting · ${data.running ?? 0} running · ${data.finished ?? 0} finished, kept ${data.retentionSeconds ?? 0}s ${data.persistence === "file" ? "on the hub's disk too (Jobs:Persistence=file), surviving a restart" : "in memory"}`;
    }
  };

  // Admin-only, like every /api/admin read; a page with no key yet simply shows nothing here.
  // Phase 144: the groups as the coordinator sees them — an auto group's placement lives here, not on any node.
  const loadShardGroups = async () => {
    const res = await fetch("/api/admin/shards/groups", { headers: adminHeaders() });
    if (!res.ok) return;
    latestShardGroups = (await res.json()).groups ?? [];
    renderShardTunnels(latestNodes ?? []);
  };
  // Phase 148: who gave how much to groups — the memory set aside while a group ran on it, and the tokens through its layers.
  const renderShardContribution = (data) => {
    const body = document.getElementById("shard-contribution");
    const meta = document.getElementById("shard-contribution-meta");
    if (!body) return;
    const nodes = data?.nodes ?? [];
    if (meta) meta.textContent = data?.since ? `Since ${new Date(data.since).toLocaleString()} — ${data.note ?? ""}` : "";
    if (nodes.length === 0) {
      body.innerHTML = `<tr><td colspan="8" class="empty">No node offers memory to groups, and none has given any since this coordinator started.</td></tr>`;
      return;
    }
    const span = s => s < 60 ? `${Math.round(s)} s` : s < 3600 ? `${(s / 60).toFixed(1)} min` : `${(s / 3600).toFixed(2)} h`;
    const num = n => Math.round(n ?? 0).toLocaleString();
    body.innerHTML = nodes.map(n => {
      const per = (n.groups ?? []).map(g => `${escapeHtml(g.group)}${g.community ? " (community)" : ""}: ${num(g.shareTokens)} of ${num(g.promptTokens + g.generatedTokens)} tokens, ${g.mibHours.toFixed(2)} MiB·h`).join("\n");
      const name = `${escapeHtml(n.name)}${n.organisation ? ` <span class="matrix-no">${escapeHtml(n.organisation)}</span>` : ""}${n.connected ? "" : ` <span class="pill" title="not connected now — what it gave is kept until this coordinator restarts">left</span>`}`;
      const now = (n.groupsNow ?? []).map(g => `<span class="pill pill-ok">${escapeHtml(g)}</span>`).join(" ") || `<span class="matrix-no">—</span>`;
      return `<tr title="${escapeHtml(per)}"><td>${name}</td><td>${n.offerMiB == null ? "—" : `${(n.offerMiB / 1024).toFixed(1)} GiB`}</td><td>${now}</td>` +
        `<td>${span(n.seconds ?? 0)}</td><td>${((n.mibHours ?? 0) / 1024).toFixed(3)} GiB·h</td><td>${num(n.requests)}</td>` +
        `<td>${num((n.promptTokens ?? 0) + (n.generatedTokens ?? 0))}</td><td><b>${num(n.shareTokens)}</b></td></tr>`;
    }).join("");
  };
  const loadShardContribution = async () => {
    const res = await fetch("/api/admin/shards/contribution", { headers: adminHeaders() });
    if (!res.ok) return;
    renderShardContribution(await res.json());
  };
  // Phase 175: the community's book — hidden on a coordinator with neither a community node nor a book.
  const loadCommunity = async () => {
    const res = await fetch("/api/admin/community", { headers: adminHeaders() });
    if (!res.ok) return;
    const data = await res.json();
    const nodes = data.nodes ?? [];
    const accounts = data.accounts ?? [];
    document.getElementById("community-section").hidden = !data.enabled && nodes.length === 0 && !data.door?.open;
    document.getElementById("community-meta").textContent = data.enabled
      ? `${accounts.length} account(s), ${nodes.length} community node(s) now, ${data.issued.toLocaleString()} points issued; entry ${data.head.seq}, ${data.head.hash.slice(0, 16)}…${data.persisted ? "" : " — in memory only, lost at a restart"}`
      : `${nodes.length} community node(s) now; this coordinator keeps no points (Community:Enabled).`;
    // Phase 176: the door strangers come through, and the key their receipts name.
    const door = data.door ?? {};
    document.getElementById("community-door").textContent =
      (door.open ? `Door for strangers: open, ${door.connections} of ${door.maxNodes} places taken.` : "Door for strangers: closed (Auth:CommunityEnrollmentSecret is empty).")
      + (data.receiptKey ? ` Receipts are signed with key ${data.receiptKey}.` : "");
    const guest = n => n.guest ? ` <span class="pill pill-warn" title="came with the community's secret: it answers requests and is told nothing else">guest</span>` : "";
    const points = n => (n ?? 0).toLocaleString(undefined, { maximumFractionDigits: 6 });
    const earned = new Set(accounts.map(a => a.account));
    const idle = nodes.filter(n => !earned.has(n.account));
    document.getElementById("community-accounts").innerHTML =
      accounts.map(a => `<tr><td><code>${escapeHtml(a.account)}</code></td><td>${nodes.filter(n => n.account === a.account).map(n => escapeHtml(n.name) + guest(n)).join(", ") || "—"}</td><td><b>${points(a.points)}</b></td><td>${points(a.pending)}</td></tr>`).join("")
      + idle.map(n => `<tr><td>${n.account ? `<code>${escapeHtml(n.account)}</code>` : "no account"}</td><td>${escapeHtml(n.name)}${guest(n)}</td><td>0</td><td>0</td></tr>`).join("");
  };
  setInterval(() => loadCommunity().catch(() => {}), 10000);
  loadCommunity().catch(() => {});

  setInterval(() => { loadShardGroups().catch(() => {}); loadShardContribution().catch(() => {}); }, 5000);
  loadShardGroups().catch(() => {});
  loadShardContribution().catch(() => {});
  document.addEventListener("click", async (e) => {
    const name = e.target?.dataset?.replaceGroup;
    if (!name) return;
    e.target.disabled = true;
    await fetch(`/api/admin/shards/groups/${encodeURIComponent(name)}/replace`, { method: "POST", headers: adminHeaders() }).catch(() => {});
    await loadShardGroups().catch(() => {});
  });

  const loadJobs = async () => {
    const res = await fetch("/api/admin/jobs", { headers: adminHeaders() });
    if (res.ok) renderJobs(await res.json());
  };

  setInterval(() => loadAliases().catch(() => {}), 10000);
  loadAliases().catch(() => {});

  setInterval(() => loadJobs().catch(() => {}), 3000);
  loadJobs().catch(() => {});

  // ------------------------------------------------------------------ batches (phase 162)

  const batchPill = (status) => {
    const cls = status === "completed" ? "pill-ok"
      : status === "in_progress" || status === "finalizing" || status === "validating" ? "pill-warn"
        : status === "cancelling" || status === "cancelled" || status === "expired" ? "pill-muted" : "pill-err";
    return `<span class="pill ${cls}">${escapeHtml(status)}</span>`;
  };

  const renderBatches = (data) => {
    const tbody = document.getElementById("batches");
    const meta = document.getElementById("batches-meta");
    if (!tbody) return;
    if (!data.enabled) {
      tbody.innerHTML = `<tr><td colspan="7" class="empty">Batches are off on this hub (Batches:Enabled).</td></tr>`;
      if (meta) meta.textContent = "";
      return;
    }
    const list = data.batches ?? [];
    const unix = (t) => t ? new Date(t * 1000) : null;
    if (list.length === 0) {
      tbody.innerHTML = `<tr><td colspan="7" class="empty">No batches. A client uploads a JSONL file to POST /v1/files and creates one with POST /v1/batches.</td></tr>`;
    } else {
      tbody.innerHTML = list.map(b => {
        const counts = b.request_counts ?? {};
        const ended = unix(b.completed_at ?? b.failed_at ?? b.expired_at ?? b.cancelled_at) ?? new Date();
        const s = Math.max(0, Math.round((ended - unix(b.created_at)) / 1000));
        const why = (b.errors?.data ?? []).slice(0, 1).map(e => `<div class="why">${escapeHtml(e.message ?? e.code ?? "")}</div>`).join("");
        return `<tr class="${b.status === "failed" ? "row-error" : ""}">
          <td><code>${escapeHtml(String(b.id).slice(0, 14))}</code></td>
          <td>${escapeHtml(b.client ?? "")}</td>
          <td><code>${escapeHtml(b.endpoint)}</code></td>
          <td>${batchPill(b.status)}${why}</td>
          <td>${counts.completed ?? 0} answered · ${counts.failed ?? 0} failed · of ${counts.total ?? 0}</td>
          <td>${unix(b.created_at)?.toLocaleString() ?? ""}</td>
          <td>${s >= 3600 ? `${(s / 3600).toFixed(1)} h` : s >= 60 ? `${Math.floor(s / 60)}m ${s % 60}s` : `${s}s`}</td>
        </tr>`;
      }).join("");
    }
    if (meta) {
      const mib = (n) => `${((n ?? 0) / 1048576).toFixed(1)} MiB`;
      const kept = data.persistence === "file" ? "on the hub's disk too (Batches:Persistence=file), surviving a restart"
        : data.persistence === "postgres" ? "in the cluster's Postgres too (Batches:Persistence=postgres), readable from every member"
          : "in memory only — a restart loses them (Batches:Persistence)";
      meta.textContent = `${list.length} batch(es) · files ${mib(data.storedBytes)} of ${mib(data.maxStoredBytes)} · kept ${data.retentionSeconds ?? 0}s ${kept}. Input files are never written.`;
    }
  };

  const loadBatches = async () => {
    const res = await fetch("/api/admin/batches", { headers: adminHeaders() });
    if (res.ok) renderBatches(await res.json());
  };

  setInterval(() => loadBatches().catch(() => {}), 5000);
  loadBatches().catch(() => {});

  // ------------------------------------------------------------------ engines (phase 95)

  const engineStatePill = (engine) => {
    const cls = engine.state === "running" ? "pill-ok"
      : engine.state === "starting" ? "pill-warn"
        : engine.state === "stopped" ? "pill-muted" : "pill-err";
    return `<span class="pill ${cls}">${escapeHtml(engine.state)}</span>`;
  };

  const renderEngines = (status) => {
    const tbody = document.getElementById("engines");
    if (!tbody) return;

    const rows = (status?.nodes ?? [])
      .filter(n => Array.isArray(n.engines) && n.engines.length > 0)
      .flatMap(n => n.engines.map(e => ({ node: n, engine: e })));

    if (rows.length === 0) {
      emptyRow("engines", 9, "No node runs several engines. List them under Backend:Engines on a node to start and stop them here.");
      return;
    }

    tbody.innerHTML = rows.map(({ node, engine }) => {
      const kinds = (engine.kinds ?? []).map(k => `<span class="label-chip">${escapeHtml(k)}</span>`).join("");
      const models = (engine.models ?? []).length
        ? (engine.models ?? []).map(m => `<code>${escapeHtml(m)}</code>`).join(" ")
        : `<span class="matrix-no">—</span>`;
      const running = engine.state !== "stopped";
      const action = running ? "stop" : "start";
      const source = engine.launched ? " · launched" : "";
      return `
        <tr class="${engine.state === "failed" || engine.state === "unreachable" ? "row-error" : ""}">
          <td>${escapeHtml(node.name)}</td>
          <td><code>${escapeHtml(engine.name)}</code>${engine.autostart ? "" : ` <span class="pill pill-muted" title="Autostart is false on the node">manual</span>`}</td>
          <td>${escapeHtml(engine.type)}${source}</td>
          <td>${engineStatePill(engine)}</td>
          <td>${kinds || `<span class="matrix-no">—</span>`}</td>
          <td>${models}${contextTiers(engine.context)}</td>
          <td>${engine.inFlight ?? 0}</td>
          <td>${engine.lastError ? `<span class="why">${escapeHtml(engine.lastError)}</span>` : `<span class="matrix-no">—</span>`}</td>
          <td><button type="button" data-eaction="${action}" data-node="${encodeURIComponent(node.nodeId)}" data-engine="${encodeURIComponent(engine.name)}">${running ? "Stop" : "Start"}</button></td>
        </tr>`;
    }).join("");
  };

  // Phase 153: a llama.cpp engine's long context on the slot, in RAM and on disk — counts and sizes, never text.
  const contextTiers = (context) => {
    if (!context) return "";
    const gib = (bytes) => `${(bytes / 1073741824).toFixed(1)} GiB`;
    const c = context.counts ?? {};
    const restore = c.lastRestoreMs != null ? ` · last restore ${(c.lastRestoreMs / 1000).toFixed(1)} s` : "";
    const why = context.lastError ? `<div class="why">${escapeHtml(context.lastError)}</div>` : "";
    return `<div class="meta" title="slot = still loaded · RAM = llama.cpp's prompt cache · disk = slot files the node wrote">
      context: slot ${c.slot ?? 0} · RAM ${c.ram ?? 0} · disk ${c.disk ?? 0} · computed ${c.miss ?? 0}<br>
      disk ${gib(context.diskHeldBytes ?? 0)} of ${gib(context.diskBudgetBytes ?? 0)} in ${(context.entries ?? []).length} file(s)${restore}</div>${why}`;
  };

  // ------------------------------------------------------------------ versions & updates (phase 101)

  const updateStatePill = (update) => {
    const cls = update.state === "up-to-date" ? "pill-ok"
      : update.state === "available" || update.state === "downloading" || update.state === "applying" ? "pill-warn"
        : update.state === "failed" ? "pill-err" : "pill-muted";
    return `<span class="pill ${cls}">${escapeHtml(update.state)}</span>`;
  };

  const updateMode = (update) => {
    if (update.auto) return `<span class="pill pill-ok" title="Update:Auto — applies a release by itself once idle">automatic</span>`;
    if (update.allowFromHub) return `<span class="pill pill-muted" title="Update:AllowFromHub — waits for an admin to press Update">on request</span>`;
    if (update.check) return `<span class="pill pill-muted" title="Update:Check only — reports releases, updated by hand on the box">report only</span>`;
    return `<span class="pill pill-muted" title="Update:Check is off">off</span>`;
  };

  const renderUpdates = (status) => {
    const tbody = document.getElementById("updates");
    if (!tbody) return;

    const nodes = status?.nodes ?? [];
    if (nodes.length === 0) {
      emptyRow("updates", 8, "No nodes connected.");
      return;
    }

    tbody.innerHTML = nodes.map(node => {
      const u = node.update;
      if (!u) {
        return `
        <tr>
          <td>${escapeHtml(node.name)}</td>
          <td><code>${escapeHtml(node.version ?? "")}</code></td>
          <td colspan="6"><span class="matrix-no">a release before v3.66 — updated by hand</span></td>
        </tr>`;
      }
      const available = u.available
        ? (u.releaseUrl ? `<a href="${escapeHtml(u.releaseUrl)}" target="_blank" rel="noopener"><code>${escapeHtml(u.available)}</code></a>` : `<code>${escapeHtml(u.available)}</code>`)
        : `<span class="matrix-no">—</span>`;
      const checked = u.lastCheckedUtc ? new Date(u.lastCheckedUtc).toLocaleString() : "never";
      const note = u.lastError ?? (!u.canApply ? u.whyNot : null) ?? u.lastUpdate;
      const busy = u.state === "downloading" || u.state === "applying";
      const canUpdate = u.allowFromHub && u.canApply && !busy;
      const buttons = [
        (u.check || u.allowFromHub) ? `<button type="button" data-uaction="check" data-node="${encodeURIComponent(node.nodeId)}">Check</button>` : "",
        canUpdate ? `<button type="button" data-uaction="apply" data-node="${encodeURIComponent(node.nodeId)}" data-target="${escapeHtml(u.available ?? "")}"${u.available ? "" : ` title="Checks first, then updates if there is a newer release"`}>Update</button>` : ""
      ].join(" ");
      return `
        <tr class="${u.state === "failed" ? "row-error" : ""}">
          <td>${escapeHtml(node.name)}</td>
          <td><code>${escapeHtml(u.current)}</code></td>
          <td>${available}</td>
          <td>${updateStatePill(u)}</td>
          <td>${updateMode(u)}</td>
          <td>${escapeHtml(checked)}</td>
          <td>${note ? `<span class="why">${escapeHtml(note)}</span>` : `<span class="matrix-no">—</span>`}</td>
          <td>${buttons}</td>
        </tr>`;
    }).join("");
  };

  // ------------------------------------------------------------------ runtime limits (phase 102)

  const limitFields = [["cpuPercent", "%"], ["cores", ""], ["memoryMiB", " MiB"], ["vramMiB", " MiB"], ["gpus", ""]];

  const limitValue = (limits, field) => {
    const v = limits ? limits[field] : null;
    if (v === null || v === undefined) return null;
    return Array.isArray(v) ? (v.length ? v.join(",") : "none") : String(v);
  };

  // One cell: what is in force, the node's own ceiling (which this hub sees and never changes), what
  // this hub asked for, and — on hover — how the node holds it.
  const limitCell = (group, field, unit) => {
    const mine = limitValue(group.node, field);
    const hub = limitValue(group.hub, field);
    const eff = limitValue(group.effective, field);
    const how = group.enforcement?.[field];
    if (eff === null) return `<td><span class="matrix-no">—</span></td>`;
    const held = how && how.startsWith("none") ? "pill-err" : "pill-ok";
    return `<td><span class="pill ${held}" title="${escapeHtml(how ?? "")}">${escapeHtml(eff + unit)}</span>`
      + (mine !== null ? `<div class="why" title="Node:ResourceLimits:Engines on the box — read-only here">node: ${escapeHtml(mine + unit)}</div>` : "")
      + (hub !== null ? `<div class="why">hub: ${escapeHtml(hub + unit)}</div>` : "")
      + `</td>`;
  };

  const renderLimits = (status) => {
    const tbody = document.getElementById("limits");
    if (!tbody) return;

    const nodes = status?.nodes ?? [];
    if (nodes.length === 0) {
      emptyRow("limits", 9, "No nodes connected.");
      return;
    }

    tbody.innerHTML = nodes.map(node => {
      const groups = node.limits?.groups ?? [];
      const add = `<button type="button" data-laction="add" data-node="${encodeURIComponent(node.nodeId)}">Limit a runtime…</button>`;
      if (groups.length === 0) {
        return `
        <tr>
          <td>${escapeHtml(node.name)}</td>
          <td colspan="7"><span class="matrix-no">nothing limited</span></td>
          <td>${add}</td>
        </tr>`;
      }
      return groups.map((g, i) => {
        const uses = [
          g.processes ? `${g.processes} process(es)` : "not running",
          g.cpuPercent !== null && g.cpuPercent !== undefined ? `CPU ${g.cpuPercent}%` : null,
          g.memoryMiB !== null && g.memoryMiB !== undefined ? `${g.memoryMiB} MiB` : null,
          g.vramMiB !== null && g.vramMiB !== undefined ? `VRAM ${g.vramMiB} MiB` : null
        ].filter(Boolean).join(" · ");
        const buttons = [
          `<button type="button" data-laction="set" data-node="${encodeURIComponent(node.nodeId)}" data-group="${escapeHtml(g.group)}" data-current="${escapeHtml(JSON.stringify(g.hub ?? {}))}">Set…</button>`,
          g.hub ? `<button type="button" data-laction="clear" data-node="${encodeURIComponent(node.nodeId)}" data-group="${escapeHtml(g.group)}">Clear hub's</button>` : "",
          i === groups.length - 1 ? add : ""
        ].join(" ");
        return `
        <tr class="${g.breaches ? "row-error" : ""}">
          <td>${i === 0 ? escapeHtml(node.name) : ""}</td>
          <td><code>${escapeHtml(g.group)}</code></td>
          ${limitFields.map(([field, unit]) => limitCell(g, field, unit)).join("")}
          <td>${escapeHtml(uses)}${g.told && g.told.length ? `<div class="why">told: <code>${escapeHtml(g.told.join(" · "))}</code></div>` : ""}${g.breaches ? `<div class="why">stopped ${g.breaches}×: ${escapeHtml(g.lastBreach ?? "")}</div>` : ""}</td>
          <td>${buttons}</td>
        </tr>`;
      }).join("");
    }).join("");
  };

  // ------------------------------------------------------------------ colibri catalogue (phase 97)

  const colibriStatePill = (model) => {
    const cls = model.state === "loaded" ? "pill-ok"
      : model.state === "loading" ? "pill-warn"
        : model.state === "unloaded" ? "pill-muted" : "pill-err";
    return `<span class="pill ${cls}">${escapeHtml(model.state)}</span>`;
  };

  // The node reports on its model loop (a minute by default), so idle time is carried forward from
  // the report's own timestamp rather than shown frozen at whatever it was then.
  const idleNow = (model, catalogue) => {
    const since = Date.parse(catalogue.atUtc);
    const drift = Number.isNaN(since) ? 0 : Math.max(0, (Date.now() - since) / 1000);
    return Math.round(model.idleSeconds + drift);
  };

  // Phase 99: the same table for a Strata catalogue — `key` is the status block and the tbody id.
  const renderCatalogue = (status, key, empty) => {
    const tbody = document.getElementById(key);
    if (!tbody) return;

    const nodes = (status?.nodes ?? []).filter(n => n[key] && Array.isArray(n[key].models));
    const rows = nodes.flatMap(n => n[key].models.map((m, i) => ({ node: n, catalogue: n[key], model: m, first: i === 0 })));

    if (rows.length === 0) {
      emptyRow(key, 9, nodes.length ? "Nothing installed yet." : empty);
      return;
    }

    tbody.innerHTML = rows.map(({ node, catalogue, model, first }) => {
      const minutes = Math.round((catalogue.idleUnloadSeconds ?? 0) / 60);
      const mode = !first ? "" : `
        <span class="pill ${catalogue.onDemand ? "pill-ok" : "pill-muted"}" title="${catalogue.maxLoaded} loaded at most">${catalogue.onDemand ? `on demand · ${minutes} min` : "kept loaded"}</span>
        <button type="button" data-caction="${catalogue.onDemand ? "on-demand/disable" : "on-demand/enable"}" data-node="${encodeURIComponent(node.nodeId)}">${catalogue.onDemand ? "Keep loaded" : "On demand"}</button>`;
      const loadedOrPinned = model.pinned || model.state === "loaded" || model.state === "loading";
      const action = model.pinned ? "unload" : "load";
      return `
        <tr class="${model.state === "failed" ? "row-error" : ""}">
          <td>${first ? escapeHtml(node.name) : ""}${first && !catalogue.running ? ` <span class="pill pill-muted">stopped</span>` : ""}</td>
          <td>${mode}</td>
          <td><code>${escapeHtml(model.name)}</code>${model.images ? ` <span class="label-chip" title="Set up with the image encoder: it reads a chat's pictures">pictures</span>` : ""}</td>
          <td>${colibriStatePill(model)}</td>
          <td>${model.pinned ? `<span class="matrix-yes">yes</span>` : `<span class="matrix-no">—</span>`}</td>
          <td>${model.inFlight ?? 0}</td>
          <td>${model.idleSeconds == null ? `<span class="matrix-no">—</span>` : escapeHtml(fmtSeconds(idleNow(model, catalogue)))}</td>
          <td>${model.lastError ? `<span class="why">${escapeHtml(model.lastError)}</span>` : `<span class="matrix-no">—</span>`}</td>
          <td><button type="button" data-caction="models/${encodeURIComponent(model.name)}/${action}" data-node="${encodeURIComponent(node.nodeId)}" title="${model.pinned ? "Unpin and stop it" : (loadedOrPinned ? "Pin it so it stays loaded" : "Load it and keep it loaded")}">${model.pinned ? "Unload" : "Load"}</button></td>
        </tr>`;
    }).join("");
  };

  const renderColibri = (status) => renderCatalogue(status, "colibri",
    "No node serves a colibri catalogue. Point Colibri:Serve:ModelsDir at its converted models to pick them from here.");

  const renderStrata = (status) => {
    renderCatalogue(status, "strata",
      "No node serves a Strata install. Point Strata:Root at one, with a strata backend or engine, to pick its models from here.");
    renderStrataInstall(status);
  };

  // The install picker: nodes that can install (HuggingFace:Enabled reports a list), then that node's sizes.
  const renderStrataInstall = (status) => {
    const nodeSelect = document.getElementById("strata-node");
    const modelSelect = document.getElementById("strata-model");
    if (!nodeSelect || !modelSelect) return;

    const nodes = (status?.nodes ?? []).filter(n => n.strata && Array.isArray(n.strata.installable));
    const chosen = nodeSelect.value;
    nodeSelect.innerHTML = nodes.length
      ? nodes.map(n => `<option value="${escapeHtml(n.nodeId)}">${escapeHtml(n.name)}</option>`).join("")
      : `<option value="">no node installs Strata models</option>`;
    if (nodes.some(n => n.nodeId === chosen)) nodeSelect.value = chosen;

    const node = nodes.find(n => n.nodeId === nodeSelect.value);
    const pick = modelSelect.value;
    // Phase 100: with "with pictures" ticked, a size installed without them can be picked — setup adds the encoder.
    const withPictures = document.getElementById("strata-vision")?.checked;
    const images = new Map((node?.strata.models ?? []).map(m => [m.name, m.images]));
    modelSelect.innerHTML = (node?.strata.installable ?? []).map(i => {
      const pictures = images.get(i.name) === true;
      const closed = i.installed && (pictures || !withPictures);
      const state = !i.installed ? "" : pictures ? " (installed, with pictures)" : withPictures ? " (installed: add pictures)" : " (installed)";
      return `<option value="${escapeHtml(i.name)}"${closed ? " disabled" : ""}>${escapeHtml(i.name)}${state} — ${escapeHtml(i.about)}</option>`;
    }).join("");
    if ([...modelSelect.options].some(o => o.value === pick && !o.disabled)) modelSelect.value = pick;
  };

  const corpusStatePill = (corpus) => {
    if (!corpus.enabled) return `<span class="pill pill-muted">off</span>`;
    const cls = corpus.status === "running" ? "pill-ok" : corpus.status === "failed" ? "pill-err" : "pill-warn";
    return `<span class="pill ${cls}">${escapeHtml(corpus.status)}</span>`;
  };

  const renderCorpora = (status) => {
    const tbody = document.getElementById("corpora");
    if (!tbody) return;

    const rows = (status?.nodes ?? []).filter(n => n.corpus).map(n => ({ node: n, corpus: n.corpus }));

    if (rows.length === 0) {
      emptyRow("corpora", 7, "No node hosts a corpus. Assign one with a profile's retrieval block.");
      return;
    }

    tbody.innerHTML = rows.map(({ node, corpus }) => {
      const collections = (corpus.collections ?? []);
      const names = collections.length
        ? `<div class="replica-list">${collections.map(c =>
            `<span class="replica-chip" title="dim ${c.dimension}">${escapeHtml(c.name)}</span>`).join("")}</div>`
        : `<span class="matrix-no">—</span>`;
      const records = collections.reduce((sum, c) => sum + (c.records ?? 0), 0);
      return `
        <tr class="${corpus.status === "failed" ? "row-error" : ""}">
          <td>${escapeHtml(node.name)} <code>${escapeHtml(node.nodeId)}</code></td>
          <td>${corpusStatePill(corpus)}</td>
          <td>${escapeHtml(corpus.provider ?? "—")}</td>
          <td>${names}</td>
          <td>${collections.length ? records : `<span class="matrix-no">—</span>`}</td>
          <td>${corpus.error ? `<span class="why">${escapeHtml(corpus.error)}</span>` : `<span class="matrix-no">—</span>`}</td>
          <td>${escapeHtml(fmtRelativeAge(corpus.atUtc))}</td>
        </tr>`;
    }).join("");
  };

  // Phase 45, D1. Everything that is *not* doing what it was told, in one strip, above the fold.
  // Desired and effective are both on the row, because "it did not take" without "and here is what
  // stopped it" is the support conversation this panel exists to prevent.
  const renderRefusals = (status) => {
    const section = document.getElementById("refusals-section");
    const host = document.getElementById("refusals");
    if (!section || !host) return;

    const items = [];

    // Phase 66, D4. A provider is not a node, so these rows name the provider in the "where"
    // column. A missing credential is deliberately not a startup refusal — an openai-compatible
    // endpoint on your own network legitimately has none — which is exactly what makes it the
    // "I turned it on and nothing happened" this strip exists for.
    for (const provider of status?.providers ?? []) {
      if (provider.credential === "absent") {
        items.push({
          kind: "provider", where: provider.id, what: "credential",
          why: "the provider is enabled and maps models, and no ApiKey is set — a vendor will answer the first prompt with a 401"
        });
      }
      if (provider.failed > 0 && provider.lastError) {
        items.push({
          kind: "provider", where: provider.id, what: provider.lastModel ?? "dispatch",
          why: provider.policy === "only"
            // `only` means a node holding that name never serves it (65 D3), so this failure has
            // no backstop by construction — the request 502s even on a fleet that could answer.
            ? `${provider.lastError} — Policy is 'only', so the fleet does not catch these`
            : provider.lastError
        });
      }
    }

    for (const node of status?.nodes ?? []) {
      const label = `${node.name} (${node.nodeId})`;

      // Phase 69. The row this strip was always missing: a node that is connected, green by every
      // other measure, and cannot answer. The two states get different sentences because they need
      // different fixes — nothing listening is a server to start, a wedge is one to stop first.
      if (node.backendHealth && node.backendHealth !== "healthy") {
        items.push({
          kind: "backend", where: label, what: node.ollamaEndpoint,
          why: node.backendHealth === "unreachable"
            ? "nothing is listening at the node's inference backend — the node is connected and takes no work until it answers"
            : "the node's inference backend accepts connections and never answers — it is wedged, and takes no work until it is restarted"
        });
      }

      // Phase 82. A node's own Node:ResourceLimits cap, tripped — an operator's own ceiling, not a
      // fault, so the sentence says "capped", not "unhealthy".
      if (node.resourceThrottled === true) {
        items.push({
          kind: "resource", where: label,
          why: "this node's own Node:ResourceLimits cap is tripped — it takes no new work until its CPU/GPU usage falls and stays down"
        });
      }

      const profile = node.profile;
      if (profile?.status === "conflict") {
        items.push({
          kind: "profile", where: label,
          what: `matched by ${(profile.conflicts ?? []).join(", ")}`,
          why: "two profiles select this node, so the hub sent neither and it kept what it had (phase-43 D4)"
        });
      }
      for (const refusal of profile?.refusals ?? []) {
        items.push({
          kind: "profile", where: label,
          what: `${profile.name ?? "?"}@${profile.revision}: ${refusal.item}`,
          why: refusal.reason
        });
      }

      for (const tool of node.tools?.tools ?? []) {
        if (tool.state === "not-allowed") {
          items.push({
            kind: "tool", where: label, what: tool.id,
            why: "the manifest is on the box but Tools:Allowed does not name it, so it was never started"
          });
        } else if (tool.state === "stopped") {
          items.push({ kind: "tool", where: label, what: tool.id, why: tool.lastError ?? "the pool gave up starting it" });
        } else if (tool.state === "suspended") {
          items.push({ kind: "tool", where: label, what: tool.id, why: "switched off by this node's profile" });
        } else if (toolIsDegraded(tool)) {
          // Still inside its restart budget, so not "stopped" — but it is declared for work it
          // currently cannot do, and that is the strip's whole subject.
          items.push({ kind: "tool", where: label, what: tool.id, why: tool.lastError });
        }
      }

      if (node.corpus?.enabled && node.corpus.status === "failed") {
        items.push({ kind: "corpus", where: label, what: node.corpus.provider, why: node.corpus.error ?? "the corpus did not start" });
      }

      // Phase 51. A recipe the node holds and will not offer is invisible everywhere else: it is
      // simply absent from the capability list, which reads exactly like a model nobody installed.
      // `not-ready` is deliberately NOT on the strip — weights that are still downloading are a
      // fleet working correctly, and a strip that cried about every cold start would be a strip
      // people learn to close.
      // Phase 59: the same list now carries video recipes, and the strip says which — the fix for
      // an unlicensed 20B video model and an unlicensed SDXL are the same shape and different
      // sentences, and "over-budget" is the expected state of a 14B on a 24 GB card rather than a
      // surprise.
      for (const recipe of node.tools?.images ?? []) {
        if (recipe.offered || recipe.reason === "not-ready") continue;

        items.push({
          kind: recipe.media === "video" ? "video" : "image", where: label, what: recipe.id,
          why: recipe.reason === "unlicensed"
            ? `licence '${recipe.licenseId}' is not permissive and is not in Tools:Image:AcceptedLicenses`
            : recipe.reason === "over-budget"
              ? `wants ${recipe.vramMiB} MiB and does not fit this node's declared VRAM budget minus its reserve`
              : "switched off on this node by a coordinator profile"
        });
      }
    }

    if (items.length === 0) {
      section.style.display = "none";
      host.innerHTML = "";
      return;
    }

    section.style.display = "";
    // "Where" rather than "Node" since phase 66: a provider row names a vendor the operator
    // configured, and calling that column Node would make the strip lie about half its rows.
    host.innerHTML = `<table><thead><tr><th>What</th><th>Where</th><th>Item</th><th>Why</th></tr></thead><tbody>` +
      items.map(i => `
        <tr class="refusal-row">
          <td><span class="pill pill-warn">${escapeHtml(i.kind)}</span></td>
          <td>${escapeHtml(i.where)}</td>
          <td><code>${escapeHtml(i.what ?? "—")}</code></td>
          <td><span class="why">${escapeHtml(i.why ?? "")}</span></td>
        </tr>`).join("") + `</tbody></table>`;
  };

  // Desired (the profile the hub matched) beside effective (what the node reports running), which
  // is the whole of D1 in one table.
  const renderProfileNodes = (status) => {
    const tbody = document.getElementById("profile-nodes");
    if (!tbody) return;

    const rows = (status?.nodes ?? []).filter(n => n.profile);

    if (rows.length === 0) {
      emptyRow("profile-nodes", 6, "No profile matches a connected node.");
      return;
    }

    tbody.innerHTML = rows.map(n => {
      const p = n.profile;
      const detail = p.status === "conflict"
        ? `<span class="why">${escapeHtml((p.conflicts ?? []).join(", "))}</span>`
        : (p.refusals ?? []).length
          ? `<span class="why">${(p.refusals ?? []).map(r =>
              `<code>${escapeHtml(r.item)}</code> — ${escapeHtml(r.reason)}`).join("<br>")}</span>`
          : `<span class="matrix-no">—</span>`;
      return `
        <tr class="${p.status === "refused" || p.status === "conflict" ? "row-error" : ""}">
          <td>${escapeHtml(n.name)} <code>${escapeHtml(n.nodeId)}</code></td>
          <td>${escapeHtml(p.name ?? "—")}</td>
          <td>${p.revision}</td>
          <td><span class="profile-${escapeHtml(p.status)}">${escapeHtml(p.status)}</span></td>
          <td>${capabilityChips(n.capabilities)}${n.maxConcurrency == null ? "" : `<span class="label-chip">max ${n.maxConcurrency}</span>`}</td>
          <td>${detail}</td>
        </tr>`;
    }).join("");
  };

  // ---------------------------------------------------------------- actions

  const setRowMessage = (nodeId, text, isError) => {
    if (!text) {
      rowMessages.delete(nodeId);
    } else {
      rowMessages.set(nodeId, { text, isError: Boolean(isError) });
    }
  };

  const refreshRender = () => {
    if (latestStatus) {
      document.getElementById("version").textContent = `v${latestStatus.coordinatorVersion}`;
      document.getElementById("uptime").textContent = fmtSeconds(latestStatus.uptimeSeconds);
      renderStats(latestStatus.metrics);
      renderModels(latestStatus.models);
      renderCollections(latestStatus.vector);
      syncDocumentCollections(latestStatus.vector);
      renderCapabilityMatrix(latestStatus);
      renderProviders(latestStatus);
      renderChatGpt(latestStatus);
      renderSupply(latestStatus);
      renderTools(latestStatus);
      renderEngines(latestStatus);
      renderUpdates(latestStatus);
      renderLimits(latestStatus);
      renderColibri(latestStatus);
      renderStrata(latestStatus);
      renderCorpora(latestStatus);
      renderProfileNodes(latestStatus);
      renderImageRecipes(latestStatus);
      renderVideoRecipes(latestStatus);
      renderImageVram(latestStatus);
      renderRefusals(latestStatus);
    }
    renderNodes(latestNodes ?? []);
    renderShardTunnels(latestNodes ?? []);
    renderVectorFeed();
    renderModelNodeSelect();
  };

  // ---------------------------------------------------------------- model management

  const selectedModelNode = () =>
    (latestNodes ?? []).find(n => n.nodeId === document.getElementById("mm-node")?.value) ?? null;

  const renderModelNodeSelect = () => {
    const sel = document.getElementById("mm-node");
    if (!sel) return;
    const nodes = latestNodes ?? [];
    const prev = sel.value;
    sel.innerHTML = nodes.length === 0
      ? `<option value="">No nodes connected</option>`
      : nodes.map(n => `<option value="${escapeHtml(n.nodeId)}">${escapeHtml(n.name)} (${escapeHtml(n.nodeId.slice(0, 8))})</option>`).join("");
    if (nodes.some(n => n.nodeId === prev)) sel.value = prev;
    renderFitTerms();

    const node = selectedModelNode();
    const canManage = Boolean(node && node.supportsModelManagement);
    const note = document.getElementById("mm-note");
    for (const id of ["mm-pull", "mm-warm", "mm-unload", "mm-delete", "mm-model", "mm-engine"]) {
      const el = document.getElementById(id);
      if (!el) continue;
      el.disabled = !canManage;
      el.title = canManage ? "" : "This node's backend cannot manage models (e.g. an OpenAI/vLLM upstream — its model is fixed at launch).";
    }
    if (note) {
      note.textContent = !node
        ? "Connect a node to manage its models."
        : canManage
          ? `${node.name} runs a backend that can pull, delete, warm and unload models.`
          : `${node.name} runs a backend that cannot manage models — controls disabled.`;
    }
  };

  const postModelCommand = async (kind, nodeId, model, engine) => {
    const enc = encodeURIComponent(model);
    const base = `/api/admin/nodes/${encodeURIComponent(nodeId)}/models/${enc}`;
    const path = kind === "delete" ? base : `${base}/${kind}`;
    const url = engine ? `${path}?engine=${encodeURIComponent(engine)}` : path;
    const method = kind === "delete" ? "DELETE" : "POST";
    try {
      const res = await fetch(url, { method, headers: adminHeaders() });
      const body = await res.json().catch(() => ({}));
      if (!res.ok) {
        pushModelNote(`${kind} '${model}' failed: ${body.error ?? ("HTTP " + res.status)}`, true);
      } else if (body.reused) {
        pushModelNote(`${kind} '${model}' already running (command ${String(body.commandId).slice(0, 8)}).`, false);
      }
    } catch (err) {
      pushModelNote(`${kind} '${model}' failed: ${err.message}`, true);
    }
  };

  // Phase 74. Distinct from postModelCommand: this writes routing state (a profile field) rather
  // than running a pull/delete/warm command, so it goes through its own enable/disable routes. A
  // 409 means the VRAM precheck blocked it — offer to retry with force=true rather than silently
  // failing, since the figure behind the block is an estimate, not a measured fact.
  const postModelToggle = async (enabling, nodeId, model) => {
    const enc = encodeURIComponent(model);
    const nid = encodeURIComponent(nodeId);
    const url = `/api/admin/nodes/${nid}/models/${enc}/${enabling ? "enable" : "disable"}`;
    try {
      const res = await fetch(url, { method: "POST", headers: adminHeaders() });
      const body = await res.json().catch(() => ({}));
      if (res.status === 409 && enabling) {
        const reason = body.error ?? body.precheck?.reason ?? "this node may not have room for it";
        if (confirm(`Enabling '${model}' on this node was refused:\n\n${reason}\n\nEnable anyway (force)?`)) {
          const forced = await fetch(`${url}?force=true`, { method: "POST", headers: adminHeaders() });
          const forcedBody = await forced.json().catch(() => ({}));
          if (!forced.ok) {
            pushModelNote(`enable '${model}' failed even with force: ${forcedBody.error ?? ("HTTP " + forced.status)}`, true);
          } else {
            pushModelNote(`'${model}' enabled on this node (forced past a VRAM estimate refusal).`, false);
            queueMatrixRefresh();
          }
        }
        return;
      }
      if (!res.ok) {
        pushModelNote(`${enabling ? "enable" : "disable"} '${model}' failed: ${body.error ?? ("HTTP " + res.status)}`, true);
        return;
      }
      pushModelNote(`'${model}' ${enabling ? "enabled" : "disabled"} on this node.`, false);
      queueMatrixRefresh();
    } catch (err) {
      pushModelNote(`${enabling ? "enable" : "disable"} '${model}' failed: ${err.message}`, true);
    }
  };

  const pushModelNote = (text, isError) => {
    const note = document.getElementById("mm-note");
    if (note) {
      note.textContent = text;
      note.style.color = isError ? "var(--danger, #ff6b6b)" : "";
    }
  };

  const handleModelProgress = (frame) => {
    if (!frame || !frame.commandId) return;
    modelCommands.set(frame.commandId, { ...frame, at: Date.now() });
    renderModelProgress();
    // A completed pull/delete changes what each node holds — refresh the matrix.
    if (frame.done) queueMatrixRefresh();
  };

  const renderModelProgress = () => {
    const el = document.getElementById("mm-progress");
    if (!el) return;
    const rows = [...modelCommands.values()].sort((a, b) => b.at - a.at).slice(0, 12);
    if (rows.length === 0) {
      el.innerHTML = `<div class="empty">No model commands yet.</div>`;
      return;
    }
    el.innerHTML = rows.map(f => {
      const pct = typeof f.percent === "number" ? Math.round(f.percent) : null;
      const state = f.error ? "err" : f.done ? "ok" : "warn";
      const bar = pct === null
        ? ""
        : `<div style="height:6px;background:var(--panel-border);border-radius:3px;overflow:hidden;margin-top:4px">
             <div style="height:100%;width:${pct}%;background:${f.error ? "#ff6b6b" : "#00d4ff"}"></div></div>`;
      const detail = f.error ? escapeHtml(f.error) : `${escapeHtml(f.status)}${pct === null ? "" : ` · ${pct}%`}`;
      return `
        <div class="feed-row">
          <span class="feed-kind ${state}">${escapeHtml(f.kind)}</span>
          <span class="feed-body"><code>${escapeHtml(f.modelName)}</code> <span class="empty" style="padding:0">on ${escapeHtml(f.nodeId.slice(0, 8))}</span><br>${detail}${bar}</span>
        </div>`;
    }).join("");
  };

  let modelMatrix = null;
  let matrixFetchQueued = false;

  const fetchModelMatrix = async () => {
    if (!adminKey) return;
    try {
      const res = await fetch("/api/admin/models", { headers: adminHeaders() });
      if (!res.ok) return;
      modelMatrix = await res.json();
      renderModelMatrix();
    } catch { /* transient; next trigger refetches */ }
  };

  const queueMatrixRefresh = () => {
    if (matrixFetchQueued) return;
    matrixFetchQueued = true;
    setTimeout(() => { matrixFetchQueued = false; fetchModelMatrix(); }, 500);
  };

  const renderModelMatrix = () => {
    const el = document.getElementById("model-matrix");
    if (!el) return;
    const m = modelMatrix;
    if (!m || !m.nodes || m.nodes.length === 0) {
      el.innerHTML = `<div class="empty" style="padding:12px">No nodes connected.</div>`;
      return;
    }
    if (!m.models || m.models.length === 0) {
      el.innerHTML = `<div class="empty" style="padding:12px">No models reported by the fleet yet.</div>`;
      return;
    }
    const nodeHead = m.nodes.map(n =>
      `<th title="${escapeHtml(n.nodeId)}${n.supportsModelManagement ? "" : " — backend cannot manage models"}">${escapeHtml(n.name)}${n.cordoned ? " 🚫" : ""}${n.supportsModelManagement ? "" : " 🔒"}</th>`).join("");
    const rows = m.models.map(model => {
      const held = new Set(model.nodes);
      const disabledOn = new Set(model.disabledOn ?? []);
      const cells = m.nodes.map(n => {
        const enc = encodeURIComponent(model.name);
        const nid = encodeURIComponent(n.nodeId);
        if (held.has(n.nodeId)) {
          const del = n.supportsModelManagement
            ? ` <button data-mm="delete" data-node="${nid}" data-model="${enc}" title="Delete from this node" style="padding:1px 6px">×</button>`
            : "";
          // Phase 74: a held model can also be routing-disabled by a profile — shown dimmed with
          // an enable control, distinct from "not present" (—) and from "present" (✓).
          if (disabledOn.has(n.nodeId)) {
            return `<td style="text-align:center;color:var(--muted,#888)" title="Held but disabled for routing by a coordinator profile">✓ (off)
              <button data-mm="enable" data-node="${nid}" data-model="${enc}" title="Enable routing to this model on this node" style="padding:1px 6px">enable</button>${del}</td>`;
          }
          return `<td style="text-align:center;color:#4ade80">✓
            <button data-mm="disable" data-node="${nid}" data-model="${enc}" title="Disable routing to this model on this node" style="padding:1px 6px">off</button>${del}</td>`;
        }
        if (n.cordoned || !n.supportsModelManagement) return `<td style="text-align:center" class="empty">—</td>`;
        return `<td style="text-align:center"><button data-mm="pull" data-node="${nid}" data-model="${enc}" style="padding:1px 8px">pull</button></td>`;
      }).join("");
      return `<tr><td><code>${escapeHtml(model.name)}</code></td><td>${fmtBytes(model.sizeBytes)}</td>${cells}</tr>`;
    }).join("");
    el.innerHTML = `
      <table>
        <thead><tr><th>Model</th><th>Size</th>${nodeHead}</tr></thead>
        <tbody>${rows}</tbody>
      </table>`;
  };

  const ensureModel = async (model, replicas) => {
    try {
      const res = await fetch(`/api/admin/models/${encodeURIComponent(model)}/ensure?replicas=${replicas}`,
        { method: "POST", headers: adminHeaders() });
      const body = await res.json().catch(() => ({}));
      if (!res.ok) { pushModelNote(`ensure '${model}' failed: ${body.error ?? ("HTTP " + res.status)}`, true); return; }
      const pulling = (body.pulling ?? []).length;
      const present = (body.alreadyPresent ?? []).length;
      pushModelNote(
        `ensure '${model}' ×${replicas}: ${present} already present, pulling onto ${pulling}` +
        (body.satisfied ? "" : ` — short by ${body.decision?.shortfall ?? "?"} (${body.decision?.note ?? ""})`),
        !body.satisfied);
      queueMatrixRefresh();
    } catch (err) {
      pushModelNote(`ensure '${model}' failed: ${err.message}`, true);
    }
  };

  const applyAdminNodes = (nodes) => {
    latestNodes = nodes;
    evaluateDrains(latestNodes);
    document.getElementById("refreshed").textContent = new Date().toLocaleTimeString();
    refreshRender();
    queueMatrixRefresh();
  };

  const runAction = async (nodeId, action) => {
    const key = `${nodeId}:${action}`;
    if (pendingActions.has(key)) return;
    pendingActions.add(key);

    refreshRender();

    try {
      await callAdminAction(nodeId, action);
      toast(`${labelForAction(action)} succeeded`, `node ${nodeId}`, "ok");
    } catch (err) {
      toast(`${labelForAction(action)} failed`, `${nodeId}: ${err.message}`, "err");
    } finally {
      pendingActions.delete(key);
      await pollAdminNodesNow();
    }
  };

  const labelForAction = (action) => {
    switch (action) {
      case "cordon": return "Cordon";
      case "uncordon": return "Uncordon";
      case "drain": return "Drain";
      case "deregister": return "Deregister";
      default: return action;
    }
  };

  const confirmAndRun = (nodeId, action, prompt) => {
    if (!window.confirm(prompt)) return;
    runAction(nodeId, action);
  };

  const startDrain = async (nodeId) => {
    if (draining.has(nodeId)) return;
    if (!window.confirm(
      `Drain node "${nodeId}"?\n\nIt will be cordoned and remain connected until in-flight jobs finish.`)) {
      return;
    }

    const cordonKey = `${nodeId}:drain`;
    if (pendingActions.has(cordonKey)) return;
    pendingActions.add(cordonKey);
    draining.set(nodeId, { startedAt: Date.now() });
    setRowMessage(nodeId, "draining — waiting for in-flight jobs", false);
    refreshRender();

    try {
      await callAdminAction(nodeId, "cordon");
      toast("Drain started", `node ${nodeId} is cordoned; waiting for in-flight jobs`, "ok");
    } catch (err) {
      draining.delete(nodeId);
      setRowMessage(nodeId, null);
      toast("Drain failed", `${nodeId}: ${err.message}`, "err");
    } finally {
      pendingActions.delete(cordonKey);
      await pollAdminNodesNow();
    }
  };

  const evaluateDrains = (nodes) => {
    if (draining.size === 0) return;
    const byId = new Map(nodes.map(n => [n.nodeId, n]));
    for (const nodeId of [...draining.keys()]) {
      const node = byId.get(nodeId);
      if (!node) {
        draining.delete(nodeId);
        setRowMessage(nodeId, null);
        continue;
      }
      if (node.cordoned && node.localInFlight === 0) {
        draining.delete(nodeId);
        setRowMessage(nodeId, null);
        toast("Drain complete", `${nodeId} is idle and cordoned`, "ok");
      }
    }
  };

  // ---------------------------------------------------------------- streaming

  const parseSseBuffer = (buffer) => {
    const events = [];
    let i = 0;
    while (true) {
      // Per the SSE spec, an event terminates with a blank line — accept LF or CRLF.
      const sepLf = buffer.indexOf("\n\n", i);
      const sepCrLf = buffer.indexOf("\r\n\r\n", i);
      let sep, advance;
      if (sepLf === -1 && sepCrLf === -1) break;
      if (sepLf === -1) { sep = sepCrLf; advance = 4; }
      else if (sepCrLf === -1) { sep = sepLf; advance = 2; }
      else if (sepCrLf < sepLf) { sep = sepCrLf; advance = 4; }
      else { sep = sepLf; advance = 2; }

      const block = buffer.slice(i, sep);
      i = sep + advance;

      const ev = { event: "message", data: "" };
      for (const rawLine of block.split(/\r?\n/)) {
        if (!rawLine || rawLine.startsWith(":")) continue;
        const colon = rawLine.indexOf(":");
        const field = colon === -1 ? rawLine : rawLine.slice(0, colon);
        let value = colon === -1 ? "" : rawLine.slice(colon + 1);
        if (value.startsWith(" ")) value = value.slice(1);
        if (field === "data") {
          ev.data = ev.data ? `${ev.data}\n${value}` : value;
        } else if (field === "event") {
          ev.event = value;
        }
      }
      if (ev.data || ev.event !== "message") {
        events.push(ev);
      }
    }
    return { events, remainder: buffer.slice(i) };
  };

  const handleStreamEvent = (event) => {
    if (event.event === "snapshot") {
      try {
        const payload = JSON.parse(event.data);
        if (payload && Array.isArray(payload.nodes)) {
          applyAdminNodes(payload.nodes);
        }
      } catch (err) {
        // Malformed payload — log to console and let the next event recover.
        console.warn("admin stream: failed to parse snapshot", err);
      }
      return;
    }

    if (event.event === "model-progress") {
      try {
        handleModelProgress(JSON.parse(event.data));
      } catch (err) {
        console.warn("admin stream: failed to parse model progress", err);
      }
      return;
    }

    if (event.event && event.event.startsWith("vector.")) {
      try {
        const payload = JSON.parse(event.data);
        pushVectorEvent(payload);
        // Any vector-lifecycle event may change collection counts/placement — pull
        // a fresh status snapshot so the collections table stays honest without
        // waiting for the next 5s status poll.
        pollStatusNow();
      } catch (err) {
        console.warn("admin stream: failed to parse vector event", err);
      }
    }
  };

  const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

  const streamLoop = async () => {
    while (true) {
      if (!adminKey) {
        setStreamState("offline");
        ensureNodesPolling();
        await sleep(2000);
        continue;
      }

      let controller;
      try {
        controller = new AbortController();
        streamAbort = controller;
        setStreamState("connecting");

        const res = await fetch("/api/admin/stream", {
          headers: adminHeaders({ "Accept": "text/event-stream" }),
          cache: "no-store",
          signal: controller.signal
        });

        if (res.status === 401) {
          setStreamState("offline");
          ensureNodesPolling();
          const reprompted = promptForKey("Admin key required for live updates.");
          if (!reprompted) {
            await sleep(STREAM_RECONNECT_MAX_MS);
          }
          continue;
        }

        if (!res.ok || !res.body) {
          throw new Error(`HTTP ${res.status}`);
        }

        setStreamState("live");
        stopNodesPolling();
        streamReconnectDelay = STREAM_RECONNECT_MIN_MS;

        const reader = res.body.getReader();
        const decoder = new TextDecoder("utf-8");
        let buffer = "";

        while (true) {
          const { value, done } = await reader.read();
          if (done) break;
          buffer += decoder.decode(value, { stream: true });
          const parsed = parseSseBuffer(buffer);
          buffer = parsed.remainder;
          for (const ev of parsed.events) {
            handleStreamEvent(ev);
          }
        }

        // Normal close (server ended the stream) — fall through to reconnect.
      } catch (err) {
        if (err && err.name === "AbortError") {
          // User-triggered restart (e.g. key changed) — skip backoff, retry immediately.
          streamReconnectDelay = STREAM_RECONNECT_MIN_MS;
          if (streamAbort === controller) streamAbort = null;
          continue;
        }
        // Network drop or HTTP error — drop into polling fallback and retry.
      } finally {
        if (streamAbort === controller) {
          streamAbort = null;
        }
      }

      setStreamState("polling");
      ensureNodesPolling();
      await sleep(streamReconnectDelay);
      streamReconnectDelay = Math.min(streamReconnectDelay * 2, STREAM_RECONNECT_MAX_MS);
    }
  };

  const restartStream = () => {
    if (streamAbort) {
      streamAbort.abort();
      streamAbort = null;
    }
    streamReconnectDelay = STREAM_RECONNECT_MIN_MS;
    // streamLoop is already running; the abort triggers a fresh iteration.
  };

  // ---------------------------------------------------------------- poll loop

  const pollAdminNodesNow = async () => {
    try {
      const nodes = await fetchAdminNodes();
      if (nodes !== null) applyAdminNodes(nodes);
    } catch (err) {
      document.getElementById("refreshed").textContent = `error: ${err.message}`;
    }
  };

  const ensureNodesPolling = () => {
    if (nodesPollHandle) return;
    pollAdminNodesNow();
    nodesPollHandle = setInterval(pollAdminNodesNow, NODES_POLL_MS);
  };

  const stopNodesPolling = () => {
    if (nodesPollHandle) {
      clearInterval(nodesPollHandle);
      nodesPollHandle = null;
    }
  };

  const pollStatusNow = async () => {
    try {
      const status = await fetchStatus();
      if (status) {
        latestStatus = status;
        refreshRender();
      }
    } catch {
      // The status page is unauthenticated; if it fails we leave the previous snapshot up.
    }
  };

  // ---------------------------------------------------------------- wiring

  document.getElementById("auth-set").addEventListener("click", () => {
    if (promptForKey()) {
      restartStream();
      // The profile book is admin-scoped, so it could not be read before the key existed.
      refreshProfiles();
    }
  });
  document.getElementById("auth-clear").addEventListener("click", () => {
    setKey(null);
    restartStream();
  });

  const rebuildCollection = async (collection) => {
    if (!adminKey && !promptForKey("Admin key required for this action.")) return;
    if (!window.confirm(`Rebuild replicas of "${collection}" from the raw store?`)) return;
    try {
      const res = await fetch(`/api/admin/vector/collections/${encodeURIComponent(collection)}/rebuild`, {
        method: "POST",
        headers: adminHeaders()
      });
      if (res.status === 401) {
        promptForKey("Admin key rejected.");
        return;
      }
      if (!res.ok) {
        let detail = `HTTP ${res.status}`;
        try { const body = await res.json(); if (body?.error) detail = body.error; } catch { }
        throw new Error(detail);
      }
      toast("Rebuild started", `collection ${collection}`, "ok");
      pollStatusNow();
    } catch (err) {
      toast("Rebuild failed", `${collection}: ${err.message}`, "err");
    }
  };

  // Phase 95. Start/stop writes the node's profile (backends[name]); the node clamps it and
  // re-reports, so the row changes on the next status poll rather than optimistically here.
  const setEngineRunning = async (nodeId, engine, action) => {
    if (action === "stop" && !window.confirm(`Stop engine "${engine}"? Its models stop being routed to this node.`)) return;
    try {
      const res = await fetch(`/api/admin/nodes/${encodeURIComponent(nodeId)}/backends/${encodeURIComponent(engine)}/${action}`, {
        method: "POST",
        headers: adminHeaders()
      });
      if (res.status === 401) {
        promptForKey("Admin key required for this action.");
        return;
      }
      if (!res.ok) {
        let detail = `HTTP ${res.status}`;
        try { const body = await res.json(); if (body?.error) detail = body.error; } catch { }
        throw new Error(detail);
      }
      toast(action === "start" ? "Engine starting" : "Engine stopped", engine, "ok");
      pollStatusNow();
    } catch (err) {
      toast(`Could not ${action} engine`, `${engine}: ${err.message}`, "err");
    }
  };

  const enginesBody = document.getElementById("engines");
  if (enginesBody) {
    enginesBody.addEventListener("click", (event) => {
      const button = event.target.closest("button[data-eaction]");
      if (!button) return;
      setEngineRunning(decodeURIComponent(button.dataset.node), decodeURIComponent(button.dataset.engine), button.dataset.eaction);
    });
  }

  // Phase 101. Check / Update send the node one command; its state on the next polls shows the rest.
  const sendNodeUpdate = async (nodeId, action, target) => {
    if (action === "apply" && !window.confirm(
      `Update this node${target ? ` to ${target}` : ""}? It finishes its running jobs (up to its drain timeout), stops for about a minute and comes back on the new version.`)) return;
    try {
      const res = await fetch(`/api/admin/nodes/${encodeURIComponent(nodeId)}/update/${action}`, {
        method: "POST",
        headers: adminHeaders()
      });
      if (res.status === 401) {
        promptForKey("Admin key required for this action.");
        return;
      }
      let body = {};
      try { body = await res.json(); } catch { }
      if (!res.ok) throw new Error(body?.error ?? `HTTP ${res.status}`);
      toast(action === "apply" ? "Updating" : "Checking", body?.message ?? "", "ok");
      pollStatusNow();
    } catch (err) {
      toast(action === "apply" ? "Could not update" : "Could not check", err.message, "err");
    }
  };

  const updatesBody = document.getElementById("updates");
  if (updatesBody) {
    updatesBody.addEventListener("click", (event) => {
      const button = event.target.closest("button[data-uaction]");
      if (!button) return;
      sendNodeUpdate(decodeURIComponent(button.dataset.node), button.dataset.uaction, button.dataset.target);
    });
  }

  // Phase 102. Set or clear this hub's limits on one runtime of one node. They go into the node's
  // profile; the node takes the smaller of its own and these, refuses anything above its own, and
  // re-reports, so the row changes on the next status poll.
  const limitKeys = { cpu: "cpuPercent", cpupercent: "cpuPercent", cores: "cores", memory: "memoryMiB", memorymib: "memoryMiB", vram: "vramMiB", vrammib: "vramMiB", gpus: "gpus" };
  const limitNames = { cpuPercent: "cpu", cores: "cores", memoryMiB: "memory", vramMiB: "vram", gpus: "gpus" };

  const parseLimits = (text) => {
    const limits = {};
    for (const part of text.split(/[\s,;]+/).filter(Boolean)) {
      const [key, value] = part.split("=");
      const field = limitKeys[(key ?? "").toLowerCase()];
      if (!field || value === undefined) throw new Error(`'${part}' is not a limit (cpu=, cores=, memory=, vram=, gpus=)`);
      limits[field] = field === "gpus"
        ? (value === "none" ? [] : value.split("+").map(Number))
        : Number(value);
    }
    return limits;
  };

  const formatLimits = (limits) => Object.entries(limits ?? {})
    .filter(([, v]) => v !== null && v !== undefined)
    .map(([k, v]) => `${limitNames[k] ?? k}=${Array.isArray(v) ? (v.length ? v.join("+") : "none") : v}`)
    .join(" ");

  const sendLimits = async (nodeId, group, limits) => {
    try {
      const res = await fetch(`/api/admin/nodes/${encodeURIComponent(nodeId)}/limits/${encodeURIComponent(group)}`, {
        method: limits ? "PUT" : "DELETE",
        headers: adminHeaders(limits ? { "Content-Type": "application/json" } : undefined),
        body: limits ? JSON.stringify(limits) : undefined
      });
      if (res.status === 401) {
        promptForKey("Admin key required for this action.");
        return;
      }
      let body = {};
      try { body = await res.json(); } catch { }
      if (!res.ok) throw new Error(body?.error ?? `HTTP ${res.status}`);
      toast(limits ? "Limits set" : "Limits cleared", `${group} on ${nodeId}`, "ok");
      pollStatusNow();
    } catch (err) {
      toast("Could not set limits", err.message, "err");
    }
  };

  const limitsBody = document.getElementById("limits");
  if (limitsBody) {
    limitsBody.addEventListener("click", (event) => {
      const button = event.target.closest("button[data-laction]");
      if (!button) return;
      const nodeId = decodeURIComponent(button.dataset.node);
      let group = button.dataset.group;
      if (button.dataset.laction === "clear") {
        sendLimits(nodeId, group, null);
        return;
      }
      if (button.dataset.laction === "add") {
        group = prompt("Which runtime? ollama, llamacpp, colibri, strata or tools");
        if (!group) return;
      }
      let current = {};
      try { current = JSON.parse(button.dataset.current ?? "{}"); } catch { }
      const text = prompt(`Limits for ${group} on ${nodeId}, at or below the node's own — e.g. cpu=50 cores=8 memory=16384 vram=12000 gpus=0+1 (gpus=none: no GPU). Empty clears this hub's.`, formatLimits(current));
      if (text === null) return;
      try {
        sendLimits(nodeId, group.trim(), text.trim() === "" ? null : parseLimits(text));
      } catch (err) {
        toast("Could not set limits", err.message, "err");
      }
    });
  }

  // Phase 97. Load/Unload/on-demand write the node's profile (colibri); the node clamps it and
  // re-reports, so the row changes on the next status poll.
  const setCatalogue = async (engine, nodeId, action) => {
    try {
      const res = await fetch(`/api/admin/nodes/${encodeURIComponent(nodeId)}/${engine}/${action}`, {
        method: "POST",
        headers: adminHeaders()
      });
      if (res.status === 401) {
        promptForKey("Admin key required for this action.");
        return;
      }
      if (!res.ok) {
        let detail = `HTTP ${res.status}`;
        try { const body = await res.json(); if (body?.error) detail = body.error; } catch { }
        throw new Error(detail);
      }
      toast(engine, action.replace("models/", "").replace("/", " "), "ok");
      pollStatusNow();
    } catch (err) {
      toast(`${engine} change refused`, err.message, "err");
    }
  };

  for (const engine of ["colibri", "strata"]) {
    document.getElementById(engine)?.addEventListener("click", (event) => {
      const button = event.target.closest("button[data-caction]");
      if (!button) return;
      setCatalogue(engine, decodeURIComponent(button.dataset.node), button.dataset.caction);
    });
  }

  // Phase 99: the node runs Strata's setup; progress arrives on the Models section's feed.
  const installStrata = async () => {
    const note = document.getElementById("strata-note");
    const nodeId = document.getElementById("strata-node")?.value;
    const model = document.getElementById("strata-model")?.value;
    const vision = document.getElementById("strata-vision")?.checked ? "yes" : undefined;
    const say = (text, bad) => { if (note) { note.textContent = text; note.style.color = bad ? "var(--err, #c33)" : ""; } };
    if (!nodeId) { say("No node can install Strata models: it needs Strata:Root and HuggingFace:Enabled.", true); return; }
    if (!model) { say("Pick a size.", true); return; }
    try {
      const res = await fetch(`/api/admin/nodes/${encodeURIComponent(nodeId)}/strata/install`, {
        method: "POST",
        headers: { ...adminHeaders(), "Content-Type": "application/json" },
        body: JSON.stringify({ model, vision })
      });
      if (res.status === 401) { promptForKey("Admin key required for this action."); return; }
      const body = await res.json().catch(() => ({}));
      if (!res.ok) throw new Error(body?.error || `HTTP ${res.status}`);
      say(`Installing ${model}${vision ? " with pictures" : ""}${body.reused ? " (already running)" : ""}: Strata's setup is downloading ${body.model}. Progress shows under Models.`, false);
    } catch (err) {
      say(`Install refused: ${err.message}`, true);
    }
  };
  document.getElementById("strata-install")?.addEventListener("click", installStrata);
  document.getElementById("strata-node")?.addEventListener("change", () => latestStatus && renderStrataInstall(latestStatus));
  document.getElementById("strata-vision")?.addEventListener("change", () => latestStatus && renderStrataInstall(latestStatus));

  const collectionsBody = document.getElementById("collections");
  if (collectionsBody) {
    collectionsBody.addEventListener("click", (event) => {
      const button = event.target.closest("button[data-vaction]");
      if (!button) return;
      const collection = decodeURIComponent(button.dataset.collection);
      const action = button.dataset.vaction;
      if (action === "rebuild") rebuildCollection(collection);
    });
  }

  // ---------------------------------------------------------------- documents (phase 23)
  //
  // Ingestion is a *client* action, not an admin one, so it is guarded by Auth:ApiKeys rather
  // than Auth:AdminApiKeys. That means this panel needs its own key: the admin key the rest of
  // the console holds will not open it. On loopback with the default config neither is required
  // and both prompts stay out of the way.

  const clientHeaders = (extra) => {
    const h = { "Accept": "application/json" };
    if (clientKey) h["Authorization"] = `Bearer ${clientKey}`;
    return Object.assign(h, extra ?? {});
  };

  const setClientKey = (value) => {
    clientKey = value && value.trim().length > 0 ? value.trim() : null;

    // One client key, two panels that need one (phase 49 added the second). Both badges, or the
    // 360° viewer would keep saying "no key" after the documents panel has just been given one.
    for (const id of ["documents-key-state", "pano-key-state", "images-key-state", "video-key-state"]) {
      const badge = document.getElementById(id);
      if (badge) badge.style.display = clientKey ? "" : "none";
    }
  };

  const promptForClientKey = (reason) => {
    const value = window.prompt(`${reason}\n\nEnter client bearer key (Auth:ApiKeys — not the admin key):`, "");
    if (value === null) return false;
    setClientKey(value);
    return clientKey !== null;
  };

  // One place that turns a documents-API response into either data or a thrown, readable error —
  // so the four callers below cannot each invent their own idea of what a 401 or a 404 means.
  const documentsFetch = async (path, init, retryOn401 = true) => {
    const res = await fetch(`/api/collections/${encodeURIComponent(documentsCollection)}/documents${path}`, {
      ...init,
      headers: clientHeaders(init?.headers)
    });

    if (res.status === 401 && retryOn401) {
      if (!promptForClientKey("Client key required or invalid.")) return null;
      return documentsFetch(path, init, false);
    }
    if (res.status === 204) return {};
    if (!res.ok) {
      let detail = `HTTP ${res.status}`;
      try { const body = await res.json(); if (body?.error) detail = body.error; } catch { }
      throw new Error(detail);
    }
    return res.json();
  };

  const renderDocuments = (documents) => {
    const tbody = document.getElementById("documents");
    const summary = document.getElementById("documents-summary");
    if (!tbody) return;

    if (!documents || documents.length === 0) {
      tbody.innerHTML = `<tr><td colspan="7" class="empty">No documents in this collection yet.</td></tr>`;
      if (summary) summary.textContent = "0 documents";
      return;
    }

    const chunks = documents.reduce((sum, d) => sum + (d.chunks ?? 0), 0);
    if (summary) {
      summary.textContent = `${documents.length} document${documents.length === 1 ? "" : "s"} · ${chunks} chunk${chunks === 1 ? "" : "s"}`;
    }

    tbody.innerHTML = documents.map(d => {
      const partial = d.status === "partial";
      const id = encodeURIComponent(d.id);
      return `
        <tr${partial ? ` class="row-error"` : ""}>
          <td><code>${escapeHtml(d.id)}</code>${d.source && d.source !== d.id ? `<div class="meta">${escapeHtml(d.source)}</div>` : ""}</td>
          <td>${d.chunks ?? 0}</td>
          <td>${fmtBytes(d.bytes ?? 0)}</td>
          <td>${escapeHtml(d.mediaType ?? "—")}</td>
          <td class="meta">${d.ingestedAt ? new Date(d.ingestedAt).toLocaleString() : "—"}</td>
          <td>${partial
            ? `<span class="pill pill-warn">partial</span>`
            : `<span class="pill pill-ok">complete</span>`}</td>
          <td><div class="actions">
            <button data-daction="preview" data-doc="${id}">Preview</button>
            <button class="danger" data-daction="delete" data-doc="${id}">Delete</button>
          </div></td>
        </tr>
        <tr id="preview-${id}" style="display:none"><td colspan="7" style="padding:0"><div class="chunk-list"></div></td></tr>`;
    }).join("");
  };

  const refreshDocuments = async () => {
    if (!documentsCollection) {
      renderDocuments([]);
      return;
    }
    try {
      const body = await documentsFetch("");
      if (body) renderDocuments(body.documents ?? []);
    } catch (err) {
      toast("Could not list documents", `${documentsCollection}: ${err.message}`, "err");
    }
  };

  const previewDocument = async (documentId) => {
    const row = document.getElementById(`preview-${encodeURIComponent(documentId)}`);
    if (!row) return;

    if (row.style.display !== "none") {
      row.style.display = "none";
      return;
    }

    try {
      const body = await documentsFetch(`/${encodeURIComponent(documentId)}/chunks`);
      if (!body) return;

      const list = row.querySelector(".chunk-list");
      list.innerHTML = (body.chunks ?? []).map(c => `
        <div class="chunk-preview">
          <div class="chunk-head">chunk ${escapeHtml(c.index ?? "?")}${c.page ? ` · page ${escapeHtml(c.page)}` : ""} · <code>${escapeHtml((c.id ?? "").slice(0, 12))}…</code></div>
          <div class="chunk-text">${escapeHtml(c.text ?? "")}</div>
        </div>`).join("");
      row.style.display = "";
    } catch (err) {
      toast("Could not read chunks", `${documentId}: ${err.message}`, "err");
    }
  };

  const deleteDocument = async (documentId) => {
    if (!window.confirm(`Delete "${documentId}" from "${documentsCollection}"?\n\nEvery chunk of it is removed from the vector store.`)) return;
    try {
      const body = await documentsFetch(`/${encodeURIComponent(documentId)}`, { method: "DELETE" });
      if (!body) return;
      toast("Document deleted", `${documentId} · ${body.chunks ?? 0} chunks removed`, "ok");
      await refreshDocuments();
      pollStatusNow();
    } catch (err) {
      toast("Delete failed", `${documentId}: ${err.message}`, "err");
    }
  };

  const uploadDocument = async (file) => {
    if (!documentsCollection) {
      toast("No collection selected", "Create a vector collection first.", "warn");
      return;
    }

    const zone = document.getElementById("documents-drop");
    zone?.classList.add("busy");
    const form = new FormData();
    form.append("file", file);

    try {
      // A 500 with status=partial is the honest outcome of a run that embedded some chunks and
      // then lost the fleet — the document is really there, in part, and saying "uploaded" would
      // be the lie this whole feature is written to avoid.
      const res = await fetch(`/api/collections/${encodeURIComponent(documentsCollection)}/documents`, {
        method: "POST",
        headers: clientKey ? { "Authorization": `Bearer ${clientKey}` } : {},
        body: form
      });

      if (res.status === 401) {
        if (promptForClientKey("Client key required or invalid.")) await uploadDocument(file);
        return;
      }

      const body = await res.json().catch(() => null);

      if (res.ok && body?.status === "unchanged") {
        toast("Already ingested", `${body.documentId} — identical bytes, no work done`, "ok");
      } else if (res.ok) {
        toast("Document ingested", `${body.documentId} · ${body.chunks} chunks embedded`, "ok");
      } else if (body?.status === "partial") {
        toast("Partially ingested",
          `${body.documentId} · ${body.chunksEmbedded}/${body.chunks} chunks — ${body.error ?? "embedding failed"}`, "err");
      } else {
        throw new Error(body?.error ?? `HTTP ${res.status}`);
      }

      await refreshDocuments();
      pollStatusNow();
    } catch (err) {
      toast("Ingest failed", `${file.name}: ${err.message}`, "err");
    } finally {
      zone?.classList.remove("busy");
    }
  };

  // Collections come from the status poll; keep the picker in step with them without stamping
  // on whatever the operator has currently selected.
  const syncDocumentCollections = (vector) => {
    const section = document.getElementById("documents-section");
    const select = document.getElementById("documents-collection");
    if (!section || !select) return;

    const names = (vector?.collections ?? []).map(c => c.name);
    section.style.display = names.length > 0 ? "" : "none";
    const playground = document.getElementById("playground-section");
    if (playground) playground.style.display = names.length > 0 ? "" : "none";
    if (names.length === 0) {
      documentsCollection = null;
      return;
    }

    const current = select.value;
    const signature = names.join(" ");
    if (signature !== documentsCollectionsSignature) {
      documentsCollectionsSignature = signature;
      select.innerHTML = names.map(n => `<option value="${escapeHtml(n)}">${escapeHtml(n)}</option>`).join("");
      select.value = names.includes(current) ? current : names[0];
    }

    if (select.value !== documentsCollection) {
      documentsCollection = select.value;
      refreshDocuments();
    }
  };

  document.getElementById("documents-collection")?.addEventListener("change", (event) => {
    documentsCollection = event.target.value;
    refreshDocuments();
  });

  document.getElementById("documents-refresh")?.addEventListener("click", refreshDocuments);

  const dropzone = document.getElementById("documents-drop");
  const fileInput = document.getElementById("documents-file");
  if (dropzone && fileInput) {
    dropzone.addEventListener("click", () => fileInput.click());
    fileInput.addEventListener("change", () => {
      if (fileInput.files?.length) uploadDocument(fileInput.files[0]);
      fileInput.value = "";
    });
    dropzone.addEventListener("dragover", (event) => {
      event.preventDefault();
      dropzone.classList.add("over");
    });
    dropzone.addEventListener("dragleave", () => dropzone.classList.remove("over"));
    dropzone.addEventListener("drop", (event) => {
      event.preventDefault();
      dropzone.classList.remove("over");
      const file = event.dataTransfer?.files?.[0];
      if (file) uploadDocument(file);
    });
  }

  document.getElementById("documents")?.addEventListener("click", (event) => {
    const button = event.target.closest("button[data-daction]");
    if (!button) return;
    const documentId = decodeURIComponent(button.dataset.doc);
    if (button.dataset.daction === "preview") previewDocument(documentId);
    if (button.dataset.daction === "delete") deleteDocument(documentId);
  });

  document.getElementById("nodes").addEventListener("click", (event) => {
    const button = event.target.closest("button[data-action]");
    if (!button) return;
    const nodeId = decodeURIComponent(button.dataset.node);
    const action = button.dataset.action;

    switch (action) {
      case "cordon":
        runAction(nodeId, "cordon");
        break;
      case "uncordon":
        runAction(nodeId, "uncordon");
        break;
      case "drain":
        startDrain(nodeId);
        break;
      case "deregister":
        confirmAndRun(nodeId, "deregister",
          `Deregister node "${nodeId}"?\n\nThis force-disconnects the node. It will re-register on reconnect.`);
        break;
    }
  });

  // --- Retrieval playground (phase 24) -----------------------------------------------------
  // Runs the same query in each mode against POST /api/collections/{c}/search and shows the ranked
  // chunks side by side. Client-scoped like the documents panel, so it reuses the same client key.
  const pgModes = [
    { label: "vector", mode: "vector", rerank: false },
    { label: "keyword", mode: "keyword", rerank: false },
    { label: "hybrid", mode: "hybrid", rerank: false },
    { label: "hybrid + rerank", mode: "hybrid", rerank: true },
  ];

  const pgColumn = (label, hits, error) => {
    let inner;
    if (error) {
      inner = `<div class="meta">${escapeHtml(error)}</div>`;
    } else if (!hits || hits.length === 0) {
      inner = `<div class="meta">no matches</div>`;
    } else {
      inner = hits.map((h, i) => {
        const cite = h.documentId
          ? `${escapeHtml(h.documentId)}${h.page ? ` · p${h.page}` : ""}`
          : `<code>${escapeHtml(h.id)}</code>`;
        return `<div class="pg-hit">
          <div><span class="pg-rank">#${i + 1}</span> ${cite} <span class="meta">${h.score.toFixed(3)}</span></div>
          <div class="pg-snippet">${escapeHtml(h.text ?? "")}</div>
        </div>`;
      }).join("");
    }
    return `<div class="card pg-col"><h3>${escapeHtml(label)}</h3>${inner}</div>`;
  };

  const pgSearchOne = async (query, spec, k) => {
    try {
      const res = await fetch(`/api/collections/${encodeURIComponent(documentsCollection)}/search`, {
        method: "POST",
        headers: clientHeaders({ "Content-Type": "application/json" }),
        body: JSON.stringify({ query, mode: spec.mode, k, rerank: spec.rerank })
      });
      if (res.status === 401) {
        promptForClientKey("Client key required for the retrieval playground.");
        return pgColumn(spec.label, null, "unauthorized");
      }
      if (!res.ok) {
        let detail = `HTTP ${res.status}`;
        try { const body = await res.json(); if (body?.error) detail = body.error; } catch { }
        return pgColumn(spec.label, null, detail);
      }
      const body = await res.json();
      return pgColumn(spec.label, body.hits, null);
    } catch (err) {
      return pgColumn(spec.label, null, err.message);
    }
  };

  const runPlayground = async () => {
    if (!documentsCollection) { toast("No collection", "Select a collection in the Documents panel first.", "err"); return; }
    const query = document.getElementById("pg-query")?.value.trim();
    if (!query) return;
    const k = Math.max(1, Math.min(50, parseInt(document.getElementById("pg-k")?.value, 10) || 5));
    const results = document.getElementById("pg-results");
    if (!results) return;
    results.innerHTML = pgModes.map(m => pgColumn(m.label, [], "searching…")).join("");
    const columns = await Promise.all(pgModes.map(m => pgSearchOne(query, m, k)));
    results.innerHTML = columns.join("");
  };

  document.getElementById("pg-run")?.addEventListener("click", runPlayground);
  document.getElementById("pg-query")?.addEventListener("keydown", (event) => {
    if (event.key === "Enter") runPlayground();
  });

  // --- Clients & usage (phase 25) -----------------------------------------------------------
  // Admin-scoped. The rows are aggregates of (client, model, counts) — the ledger holds
  // counts, never text, so there is nothing more detailed to show.
  let usageRows = [];

  const fmtInt = (n) => (n ?? 0).toLocaleString("en-US");

  const limitChips = (limits) => {
    if (!limits) return `<span class="meta">unlimited</span>`;
    const parts = [];
    if (limits.maxConcurrent != null) parts.push(`concurrent ≤ ${limits.maxConcurrent}`);
    if (limits.requestsPerMinute != null) parts.push(`${limits.requestsPerMinute} req/min`);
    if (limits.tokensPerMinute != null) parts.push(`${fmtInt(limits.tokensPerMinute)} tok/min`);
    if (limits.tokensPerDay != null) parts.push(`${fmtInt(limits.tokensPerDay)} tok/day`);
    if (limits.allowedModels?.length) parts.push(`models: ${limits.allowedModels.join(", ")}`);
    if (parts.length === 0) return `<span class="meta">unlimited</span>`;
    return `<div class="labels">${parts.map(p => `<span class="label-chip">${escapeHtml(p)}</span>`).join("")}</div>`;
  };

  const renderClients = (clients) => {
    const tbody = document.getElementById("clients");
    if (!tbody) return;
    if (!clients || clients.length === 0) {
      tbody.innerHTML = `<tr><td colspan="6" class="empty">No named clients configured — every key is anonymous and unlimited (Auth:Clients).</td></tr>`;
      return;
    }
    tbody.innerHTML = clients.map(c => `<tr>
      <td><code>${escapeHtml(c.id)}</code></td>
      <td>${limitChips(c.limits)}</td>
      <td>${fmtInt(c.live?.inFlight)}</td>
      <td>${fmtInt(c.live?.requestsLastMinute)}</td>
      <td>${fmtInt(c.live?.tokensLastMinute)}</td>
      <td>${fmtInt(c.live?.tokensToday)}</td>
    </tr>`).join("");
  };

  const renderUsage = (rows) => {
    const tbody = document.getElementById("usage");
    if (!tbody) return;
    if (!rows || rows.length === 0) {
      tbody.innerHTML = `<tr><td colspan="7" class="empty">No usage recorded for this window.</td></tr>`;
      return;
    }
    tbody.innerHTML = rows.map(r => `<tr>
      <td><code>${escapeHtml(r.clientId)}</code></td>
      <td>${escapeHtml(r.model)}</td>
      <td>${fmtInt(r.requests)}</td>
      <td>${fmtInt(r.promptTokens)}</td>
      <td>${fmtInt(r.completionTokens)}</td>
      <td>${fmtInt(r.totalTokens)}</td>
      <td>${fmtInt(r.fallbackRequests)}</td>
    </tr>`).join("");
  };

  const usageQueryString = () => {
    const params = new URLSearchParams();
    const from = document.getElementById("usage-from")?.value;
    const to = document.getElementById("usage-to")?.value;
    const client = document.getElementById("usage-client")?.value.trim();
    const model = document.getElementById("usage-model")?.value.trim();
    // Date inputs are day-granular; the ledger is UTC, so the window is [from 00:00Z, to+1d 00:00Z).
    if (from) params.set("from", `${from}T00:00:00Z`);
    if (to) {
      const end = new Date(`${to}T00:00:00Z`);
      end.setUTCDate(end.getUTCDate() + 1);
      params.set("to", end.toISOString());
    }
    if (client) params.set("clientId", client);
    if (model) params.set("model", model);
    const qs = params.toString();
    return qs ? `?${qs}` : "";
  };

  const refreshUsage = async () => {
    if (!adminKey && !promptForKey("Admin key required for usage data.")) return;
    const summary = document.getElementById("usage-summary");
    try {
      const [usageRes, clientsRes] = await Promise.all([
        fetch(`/api/admin/usage${usageQueryString()}`, { headers: adminHeaders() }),
        fetch("/api/admin/clients", { headers: adminHeaders() })
      ]);
      if (usageRes.status === 401 || clientsRes.status === 401) {
        if (promptForKey("Admin key required or invalid.")) return refreshUsage();
        return;
      }
      if (!usageRes.ok) throw new Error(`HTTP ${usageRes.status}`);
      if (!clientsRes.ok) throw new Error(`HTTP ${clientsRes.status}`);
      const usageBody = await usageRes.json();
      usageRows = usageBody.rows ?? [];
      renderUsage(usageRows);
      renderClients(await clientsRes.json());
      const totalTokens = usageRows.reduce((sum, r) => sum + (r.totalTokens ?? 0), 0);
      if (summary) summary.textContent =
        `${usageRows.length} row${usageRows.length === 1 ? "" : "s"} · ${fmtInt(totalTokens)} tokens`;
      const csvBtn = document.getElementById("usage-csv");
      if (csvBtn) csvBtn.disabled = usageRows.length === 0;
    } catch (err) {
      if (summary) summary.textContent = err.message;
      toast("Usage refresh failed", err.message, "err");
    }
  };

  const exportUsageCsv = () => {
    if (usageRows.length === 0) return;
    const esc = (v) => {
      const s = String(v ?? "");
      return /[",\n]/.test(s) ? `"${s.replaceAll('"', '""')}"` : s;
    };
    const header = "clientId,model,requests,promptTokens,completionTokens,totalTokens,fallbackRequests";
    const lines = usageRows.map(r =>
      [r.clientId, r.model, r.requests, r.promptTokens, r.completionTokens, r.totalTokens, r.fallbackRequests]
        .map(esc).join(","));
    const blob = new Blob([header + "\n" + lines.join("\n") + "\n"], { type: "text/csv" });
    const link = document.createElement("a");
    link.href = URL.createObjectURL(blob);
    link.download = `inferhub-usage-${new Date().toISOString().slice(0, 10)}.csv`;
    link.click();
    URL.revokeObjectURL(link.href);
  };

  document.getElementById("usage-refresh")?.addEventListener("click", refreshUsage);
  document.getElementById("usage-csv")?.addEventListener("click", exportUsageCsv);

  document.getElementById("mm-node")?.addEventListener("change", renderModelNodeSelect);
  const runModelCommand = (kind) => {
    const node = selectedModelNode();
    const model = document.getElementById("mm-model")?.value.trim();
    if (!node) { pushModelNote("Select a node first.", true); return; }
    if (!model) { pushModelNote("Enter a model name.", true); return; }
    postModelCommand(kind, node.nodeId, model, document.getElementById("mm-engine")?.value.trim());
  };
  // Phase 98: a Hugging Face link, downloaded by the selected node. Progress arrives on the same
  // model-progress feed as any pull.
  const pullFromHuggingFace = async () => {
    const node = selectedModelNode();
    const url = document.getElementById("hf-url")?.value.trim();
    const quant = document.getElementById("hf-quant")?.value.trim();
    if (!node) { pushModelNote("Select a node first.", true); return; }
    if (!url) { pushModelNote("Paste a Hugging Face link.", true); return; }
    try {
      const res = await fetch(`/api/admin/nodes/${encodeURIComponent(node.nodeId)}/huggingface`, {
        method: "POST",
        headers: { ...adminHeaders(), "Content-Type": "application/json" },
        body: JSON.stringify({ url, quant: quant || null })
      });
      if (res.status === 401) { promptForKey("Admin key required for this action."); return; }
      const body = await res.json().catch(() => ({}));
      if (!res.ok) throw new Error(body?.error || `HTTP ${res.status}`);
      pushModelNote(`${node.name} is fetching ${body.model}${body.reused ? " (already running)" : ""}.`, false);
    } catch (err) {
      pushModelNote(`Hugging Face download refused: ${err.message}`, true);
    }
  };
  document.getElementById("hf-pull")?.addEventListener("click", pullFromHuggingFace);
  // Phase 120: the node's own catalogue (119) and estimate (118), asked of it through the hub. The node answers by
  // its owner's terms (Node:Management, asked by its setup): off, it says why; the console shows what it said.
  const fitClassLabel = { "card": "on the card", "card-and-ram": "card + RAM", "ram": "RAM", "too-big": "too big", "unknown": "size unknown" };
  const fitMiB = (mib) => mib == null ? "—" : mib >= 1024 ? `${(mib / 1024).toFixed(1)} GiB` : `${mib} MiB`;
  const fitResults = () => document.getElementById("fit-results");
  // Its own line: the node list refresh rewrites mm-note every few seconds, and an install or a refusal must stay read.
  const fitNote = (text, isError) => {
    const note = document.getElementById("fit-note");
    if (!note) return;
    note.textContent = text;
    note.style.color = isError ? "var(--danger, #ff6b6b)" : "";
  };

  // A declaration, so the node list (rendered before this point) can call it — 120 terms follow the selected node.
  function renderFitTerms() {
    const el = document.getElementById("fit-terms");
    if (!el) return;
    const node = selectedModelNode();
    const terms = node?.management;
    if (!node) { el.textContent = ""; return; }
    if (!terms) { el.textContent = `${node.name} (${node.version ?? "?"}) is older than 3.81: it has no model management for its hub.`; return; }
    el.textContent = terms.allowFromHub
      ? `${node.name} lets this hub browse and install models` +
        `${terms.maxModelGiB ? `, at most ${terms.maxModelGiB} GiB per model` : ""}` +
        `${terms.keepFreeGiB > 0 ? `, keeping ${terms.keepFreeGiB} GiB free` : ""}.`
      : `${node.name}'s owner has not let this hub manage its models (Node:Management:AllowFromHub is off — the node's setup asks).`;
  }

  const askFit = async (path, init) => {
    const node = selectedModelNode();
    if (!node) { fitNote("Select a node first.", true); return null; }
    const res = await fetch(`/api/admin/nodes/${encodeURIComponent(node.nodeId)}/${path}`, { ...init, headers: { ...adminHeaders(), "Content-Type": "application/json" } });
    if (res.status === 401) { promptForKey("Admin key required for this action."); return null; }
    const body = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(body?.error || `HTTP ${res.status}`);
    return { node, body };
  };

  const browseFit = async () => {
    const out = fitResults();
    const params = new URLSearchParams({
      source: document.getElementById("fit-source")?.value || "all",
      sort: document.getElementById("fit-sort")?.value || "trending",
      kind: document.getElementById("fit-kind")?.value || "text",
      limit: "30"
    });
    const q = document.getElementById("fit-q")?.value.trim();
    if (q) params.set("q", q);
    if (document.getElementById("fit-only")?.checked) params.set("fitsOnly", "true");
    if (out) out.innerHTML = `<div class="empty">Asking the node…</div>`;
    try {
      const answer = await askFit(`fit/catalog?${params}`, { method: "GET" });
      if (!answer) { if (out) out.innerHTML = ""; return; }
      const { body } = answer;
      const sources = (body.sources ?? []).map(s => s.ok
        ? `${escapeHtml(s.name)}: ${s.count}`
        : `<span style="color:var(--err,#c33)">${escapeHtml(s.name)}: ${escapeHtml(s.error ?? "no answer")}</span>`).join(" · ");
      const rows = (body.entries ?? []).map(e => {
        const sizes = (e.sizes ?? []).length > 1
          ? `<select data-fit-size>${e.sizes.map(s => `<option value="${escapeHtml(s.link)}"${s.link === e.link ? " selected" : ""}>${escapeHtml(s.name)} — ${escapeHtml(fitClassLabel[s.fit?.class] ?? s.fit?.class)}, ${fitMiB(s.fit?.weightsMiB)}</option>`).join("")}</select>`
          : "";
        return `<tr title="${escapeHtml(e.fit?.why)}">
          <td>${escapeHtml(e.source)}</td>
          <td><strong>${escapeHtml(e.name)}</strong>${e.description ? `<div style="opacity:.7;font-size:12px">${escapeHtml(e.description).slice(0, 140)}</div>` : ""}</td>
          <td>${escapeHtml(fitClassLabel[e.fit?.class] ?? e.fit?.class)}</td>
          <td>${fitMiB(e.fit?.weightsMiB)}</td>
          <td>${e.downloads != null ? fmtInt(e.downloads) : ""}</td>
          <td>${sizes}</td>
          <td><button data-fit-link="${escapeHtml(e.link)}">Check fit…</button></td>
        </tr>`;
      }).join("");
      if (out) out.innerHTML = `<div style="font-size:12px;opacity:.8;margin-bottom:4px">${sources}${body.note ? ` — ${escapeHtml(body.note)}` : ""}</div>` +
        (rows ? `<table><thead><tr><th>Source</th><th>Model</th><th>Fit (weights only)</th><th>Weights</th><th>Downloads</th><th>Size</th><th></th></tr></thead><tbody>${rows}</tbody></table>`
              : `<div class="empty">Nothing listed.</div>`);
    } catch (err) {
      if (out) out.innerHTML = "";
      fitNote(`The node did not list models: ${err.message}`, true);
    }
  };

  const checkFit = async (link) => {
    const out = fitResults();
    const context = parseInt(document.getElementById("fit-context")?.value, 10) || null;
    if (!link) { fitNote("Paste a link, or choose a model from the list.", true); return; }
    document.getElementById("fit-link").value = link;
    if (out) out.innerHTML = `<div class="empty">The node is reading ${escapeHtml(link)}…</div>`;
    try {
      const answer = await askFit("fit", { method: "POST", body: JSON.stringify({ link, context }) });
      if (!answer) { if (out) out.innerHTML = ""; return; }
      const { body } = answer;
      const hub = body.hub ?? [];
      const verdict = (o) => hub.find(h => h.engine === o.engine && h.variant === o.variant);
      const rows = (body.options ?? []).map(o => {
        const may = verdict(o);
        const install = !o.available
          ? `<span style="opacity:.7">not here</span>`
          : may && !may.allowed
            ? `<span style="color:var(--err,#c33)" title="${escapeHtml(may.why)}">over the owner's disk terms</span>`
            : `<button data-fit-install data-engine="${escapeHtml(o.engine)}" data-variant="${escapeHtml(o.variant)}" data-fits="${o.fits}">Install</button>`;
        return `<tr>
          <td>${escapeHtml(o.engine)}${o.engineName && o.engineName !== o.engine ? ` (${escapeHtml(o.engineName)})` : ""}</td>
          <td>${escapeHtml(o.variant)}</td>
          <td>${o.fits ? "fits" : "<strong>does not fit</strong>"} · ${escapeHtml(o.placement)} · ${escapeHtml(o.speed)}</td>
          <td>${fitMiB(o.vramMiB)} card · ${fitMiB(o.ramMiB)} RAM · ${fitMiB(o.diskMiB)} disk</td>
          <td>${o.maxContext ?? "—"}${o.cardContext ? ` (card ${o.cardContext})` : ""}</td>
          <td style="font-size:12px">${(o.why ?? []).map(escapeHtml).join("<br>")}${may?.why ? `<br><em>${escapeHtml(may.why)}</em>` : ""}</td>
          <td>${install}</td>
        </tr>`;
      }).join("");
      const refused = (body.refused ?? []).map(r => `${escapeHtml(r.engine)}: ${escapeHtml(r.reason)}`).join(" · ");
      if (out) out.innerHTML = `<div style="font-size:12px;opacity:.8;margin-bottom:4px">${escapeHtml(body.link)} at ${body.context} tokens — the node's own estimate${refused ? ` · cannot: ${refused}` : ""}</div>` +
        (rows ? `<table><thead><tr><th>Engine</th><th>Variant</th><th>Placement</th><th>Needs</th><th>Max context</th><th>Why</th><th></th></tr></thead><tbody>${rows}</tbody></table>`
              : `<div class="empty">No engine on this node can run it.</div>`);
    } catch (err) {
      if (out) out.innerHTML = "";
      fitNote(`The node did not estimate ${link}: ${err.message}`, true);
    }
  };

  const installFit = async (engine, variant, fits) => {
    const link = document.getElementById("fit-link")?.value.trim();
    const context = parseInt(document.getElementById("fit-context")?.value, 10) || null;
    const force = !fits && confirm(`The node's estimate says ${variant} for ${engine} does not fit at ${context} tokens. Install it anyway?`);
    if (!fits && !force) return;
    try {
      const answer = await askFit("fit/install", { method: "POST", body: JSON.stringify({ link, context, engine, variant, force }) });
      if (!answer) return;
      const { node, body } = answer;
      fitNote(`${node.name} is installing ${body.model} for ${body.engine ?? engine}${body.context ? ` at ${body.context} tokens` : ""}${body.reused ? " (already running)" : ""}.`, false);
    } catch (err) {
      fitNote(`Install refused: ${err.message}`, true);
    }
  };

  // Phase 133: "fits no node, fits these three together" — every node whose owner allows it gives its machine, one reads
  // the model, and the hub's arithmetic (GroupFit) splits it by whole layers. Read-only: nothing installs or starts.
  // Phase 134: "offer:ram" is a member counted by what its owner offered groups (Node:Shards), not its whole memory.
  const groupDevice = (device) => String(device ?? "").startsWith("offer:")
    ? `<b>offered</b> · ${escapeHtml(String(device).slice(6))}`
    : escapeHtml(device);

  const groupFit = async () => {
    const out = fitResults();
    const link = document.getElementById("fit-link")?.value.trim();
    const context = parseInt(document.getElementById("fit-context")?.value, 10) || null;
    if (!link) { fitNote("Paste a link (a GGUF repository) first.", true); return; }
    if (out) out.innerHTML = `<div class="empty">Asking every node about ${escapeHtml(link)}…</div>`;
    try {
      const res = await fetch("/api/admin/fit/group", { method: "POST", headers: { ...adminHeaders(), "Content-Type": "application/json" }, body: JSON.stringify({ link, context }) });
      if (res.status === 401) { promptForKey("Admin key required for this action."); if (out) out.innerHTML = ""; return; }
      const body = await res.json().catch(() => ({}));
      const asked = (body.asked ?? []).map(a => a.ok
        ? `${escapeHtml(a.name)}: ${fitMiB(a.capacityMiB)} (${groupDevice(a.device)})`
        : `<span style="opacity:.7" title="${escapeHtml(a.why)}">${escapeHtml(a.name)}: not asked — ${escapeHtml(a.why ?? "no answer")}</span>`).join(" · ");
      if (!res.ok) { if (out) out.innerHTML = asked ? `<div style="font-size:12px">${asked}</div>` : ""; fitNote(`No group estimate: ${body.error || `HTTP ${res.status}`}`, true); return; }
      if (body.refused) { if (out) out.innerHTML = `<div style="font-size:12px">${asked}</div>`; fitNote(`${body.model}: ${body.refused}`, true); return; }
      const rows = (body.plans ?? []).map(p => {
        const verdict = !p.fits ? (p.members?.length ? `${p.members.length} nodes have the memory — <strong>but</strong> ${escapeHtml(p.why?.[p.why.length - 1] ?? "")}` : "<strong>does not fit</strong>") : p.alone ? `fits <strong>${escapeHtml(p.members[0]?.name ?? p.alone)}</strong> alone` : `fits <strong>${p.members.length} nodes</strong> together`;
        const members = (p.members ?? []).map(m => `${escapeHtml(m.name)} <span style="opacity:.7">${m.role}</span> — layers ${m.firstLayer}–${m.firstLayer + m.layers - 1} · ${fitMiB(m.memoryMiB)} of ${fitMiB(m.capacityMiB)} (${groupDevice(m.device)})`).join("<br>");
        return `<tr>
          <td>${escapeHtml(p.variant)}</td>
          <td>${verdict}</td>
          <td>${fitMiB(p.weightsMiB)} + KV ${fitMiB(p.kvMiB)}</td>
          <td style="font-size:12px">${members || "—"}</td>
          <td style="font-size:12px">${(p.why ?? []).map(escapeHtml).join("<br>")}</td>
        </tr>`;
      }).join("");
      fitNote("", false);
      if (out) out.innerHTML = `<div style="font-size:12px;opacity:.8;margin-bottom:4px">${escapeHtml(body.model)} (${escapeHtml(body.architecture ?? "?")}, ${body.layers} layers) at ${body.context} tokens — split by layers across nodes, llama.cpp RPC; read by ${escapeHtml((body.asked ?? []).find(a => a.nodeId === body.readBy)?.name ?? body.readBy)}<br>${asked}</div>` +
        (rows ? `<table><thead><tr><th>Variant</th><th>Verdict</th><th>Needs</th><th>Members and their layers</th><th>Why</th></tr></thead><tbody>${rows}</tbody></table>`
              : `<div class="empty">No variant to split.</div>`);
    } catch (err) {
      if (out) out.innerHTML = "";
      fitNote(`No group estimate: ${err.message}`, true);
    }
  };

  document.getElementById("mm-node")?.addEventListener("change", renderFitTerms);
  document.getElementById("fit-group")?.addEventListener("click", groupFit);
  document.getElementById("fit-browse")?.addEventListener("click", browseFit);
  document.getElementById("fit-check")?.addEventListener("click", () => checkFit(document.getElementById("fit-link")?.value.trim()));
  fitResults()?.addEventListener("click", (event) => {
    const check = event.target.closest("button[data-fit-link]");
    if (check) {
      const size = check.closest("tr")?.querySelector("select[data-fit-size]");
      checkFit(size?.value || check.dataset.fitLink);
      return;
    }
    const install = event.target.closest("button[data-fit-install]");
    if (install) installFit(install.dataset.engine, install.dataset.variant, install.dataset.fits === "true");
  });
  document.getElementById("mm-pull")?.addEventListener("click", () => runModelCommand("pull"));
  document.getElementById("mm-warm")?.addEventListener("click", () => runModelCommand("warm"));
  document.getElementById("mm-unload")?.addEventListener("click", () => runModelCommand("unload"));
  document.getElementById("mm-delete")?.addEventListener("click", () => runModelCommand("delete"));
  document.getElementById("mm-ensure")?.addEventListener("click", () => {
    const model = document.getElementById("mm-model")?.value.trim();
    const replicas = Math.max(1, parseInt(document.getElementById("mm-replicas")?.value, 10) || 1);
    if (!model) { pushModelNote("Enter a model name to ensure.", true); return; }
    ensureModel(model, replicas);
  });
  document.getElementById("model-matrix")?.addEventListener("click", (event) => {
    const btn = event.target.closest("button[data-mm]");
    if (!btn) return;
    const nodeId = decodeURIComponent(btn.dataset.node);
    const model = decodeURIComponent(btn.dataset.model);
    if (btn.dataset.mm === "enable" || btn.dataset.mm === "disable") {
      postModelToggle(btn.dataset.mm === "enable", nodeId, model);
      return;
    }
    postModelCommand(btn.dataset.mm, nodeId, model);
  });

  // --- Node vector-collection assignment (phase 74) -------------------------------------------

  const pushCollectionNote = (text, isError) => {
    const note = document.getElementById("coll-note");
    if (note) {
      note.textContent = text;
      note.style.color = isError ? "var(--danger, #ff6b6b)" : "";
    }
  };

  const postCollectionAssignment = async (assigning) => {
    const node = selectedModelNode();
    const collection = document.getElementById("coll-name")?.value.trim();
    if (!node) { pushCollectionNote("Select a node first (Model management, above).", true); return; }
    if (!collection) { pushCollectionNote("Enter a collection name.", true); return; }

    const url = `/api/admin/nodes/${encodeURIComponent(node.nodeId)}/collections/${encodeURIComponent(collection)}/${assigning ? "assign" : "unassign"}`;
    try {
      const res = await fetch(url, { method: "POST", headers: adminHeaders() });
      const body = await res.json().catch(() => ({}));
      if (!res.ok) {
        pushCollectionNote(`${assigning ? "assign" : "unassign"} '${collection}' failed: ${body.error ?? ("HTTP " + res.status)}`, true);
        return;
      }
      pushCollectionNote(`'${collection}' ${assigning ? "assigned to" : "unassigned from"} ${node.name}. Owner: ${body.owner ?? "?"}`, false);
      fetchStatus();
    } catch (err) {
      pushCollectionNote(`${assigning ? "assign" : "unassign"} '${collection}' failed: ${err.message}`, true);
    }
  };

  document.getElementById("coll-assign")?.addEventListener("click", () => postCollectionAssignment(true));
  document.getElementById("coll-unassign")?.addEventListener("click", () => postCollectionAssignment(false));

  // --- Node profiles (phase 43) --------------------------------------------------------------
  //
  // Admin-scoped CRUD over /api/admin/profiles. The editor is a textarea over the profile's own
  // JSON rather than a form of checkboxes: a profile is a small document with an open-ended
  // capability map and a retrieval block, and a form would have to be rewritten for every field a
  // later phase adds — while what the operator wants to paste into a ticket is the JSON anyway.

  let profileNames = [];
  let profileNamesSignature = "";

  const profileNote = (text, isError) => {
    const el = document.getElementById("profile-note");
    if (!el) return;
    el.style.display = text ? "" : "none";
    el.className = `row-msg ${isError ? "" : "info"}`;
    el.textContent = text ?? "";
  };

  const profileSummary = (text) => {
    const el = document.getElementById("profile-summary");
    if (el) el.textContent = text;
  };

  const NEW_PROFILE = {
    name: "gpu-boxes",
    selector: { labels: { role: "gpu" } },
    capabilities: { chat: true },
    maxConcurrency: 2
  };

  const showProfile = (profile) => {
    const body = document.getElementById("profile-body");
    if (body) body.value = JSON.stringify(profile, null, 2);
    profileNote(null);
  };

  const refreshProfiles = async (selectName) => {
    const select = document.getElementById("profile-pick");
    if (!select) return;

    let profiles;
    try {
      const res = await fetch("/api/admin/profiles", { headers: adminHeaders() });
      if (res.status === 401) {
        profileSummary("admin key required");
        return;
      }
      if (!res.ok) throw new Error(`HTTP ${res.status}`);
      profiles = await res.json();
    } catch (err) {
      profileSummary(`could not load profiles: ${err.message}`);
      return;
    }

    profileNames = profiles.map(p => p.name);
    const signature = profileNames.join(" ");

    if (signature !== profileNamesSignature) {
      profileNamesSignature = signature;
      select.innerHTML = profileNames.length === 0
        ? `<option value="">(none yet)</option>`
        : profileNames.map(n => `<option value="${escapeHtml(n)}">${escapeHtml(n)}</option>`).join("");
    }

    const wanted = selectName ?? select.value;
    const chosen = profiles.find(p => p.name === wanted) ?? profiles[0];

    if (chosen) {
      select.value = chosen.name;
      showProfile(chosen);
      profileSummary(`${profiles.length} profile${profiles.length === 1 ? "" : "s"} · ${chosen.name}@${chosen.revision}`);
    } else {
      profileSummary("no profiles yet — New… then Apply");
    }
  };

  const applyProfile = async () => {
    if (!adminKey && !promptForKey("Admin key required to write a profile.")) return;

    let profile;
    try {
      profile = JSON.parse(document.getElementById("profile-body").value);
    } catch (err) {
      profileNote(`that is not valid JSON: ${err.message}`, true);
      return;
    }

    const name = (profile.name ?? "").trim();
    if (!name) {
      profileNote("the profile needs a name", true);
      return;
    }

    try {
      const res = await fetch(`/api/admin/profiles/${encodeURIComponent(name)}`, {
        method: "PUT",
        headers: adminHeaders({ "Content-Type": "application/json" }),
        body: JSON.stringify(profile)
      });
      const body = await res.json().catch(() => ({}));
      if (!res.ok) throw new Error(body.error ?? `HTTP ${res.status}`);

      // What a write actually did, said out loud: how many boxes took it, and which ones two
      // profiles now select. A silent 200 is how somebody believes a fleet changed when it did not.
      const applied = body.applied ?? [];
      const conflicts = body.conflicts ?? [];
      toast(
        `${name}@${body.profile?.revision} written`,
        `${applied.length} node(s) matched${conflicts.length ? `, ${conflicts.length} in conflict` : ""}`,
        conflicts.length ? "warn" : "ok");
      profileNote(
        conflicts.length
          ? `conflict: ${conflicts.map(c => `${c.nodeId} is matched by ${(c.profiles ?? []).join(", ")}`).join("; ")}`
          : `applied to ${applied.length === 0 ? "no connected node yet" : applied.join(", ")}`,
        conflicts.length > 0);

      await refreshProfiles(name);
      pollStatusNow();
    } catch (err) {
      profileNote(err.message, true);
      toast("Profile not written", err.message, "err");
    }
  };

  const deleteProfile = async () => {
    const name = document.getElementById("profile-pick")?.value;
    if (!name) return;
    if (!adminKey && !promptForKey("Admin key required to delete a profile.")) return;
    // Deleting is not "stop configuring these boxes", it is "revert them to their own config", and
    // the confirm says so because those read the same and are not (phase-43 D2).
    if (!window.confirm(`Delete profile "${name}"? Every node it matched reverts to its own configuration.`)) return;

    try {
      const res = await fetch(`/api/admin/profiles/${encodeURIComponent(name)}`, {
        method: "DELETE",
        headers: adminHeaders()
      });
      const body = await res.json().catch(() => ({}));
      if (!res.ok) throw new Error(body.error ?? `HTTP ${res.status}`);

      const reverted = body.reverted ?? [];
      toast(`${name} deleted`, `${reverted.length} node(s) reverted to their own configuration`, "ok");
      profileNamesSignature = "";
      await refreshProfiles();
      pollStatusNow();
    } catch (err) {
      toast("Profile not deleted", err.message, "err");
    }
  };

  document.getElementById("profile-pick")?.addEventListener("change", () => refreshProfiles());
  document.getElementById("profile-new")?.addEventListener("click", () => {
    showProfile(NEW_PROFILE);
    profileSummary("editing a new profile — Apply writes it");
  });
  document.getElementById("profile-apply")?.addEventListener("click", applyProfile);
  document.getElementById("profile-delete")?.addEventListener("click", deleteProfile);

  // ---------------------------------------------------------------- Images (phase 51, D1)
  //
  // Job-centric, because "it is running and I cannot tell how far along" is the state this track
  // produces that nothing else in the console answers. Everything here comes from routes 46–50
  // already expose plus the one listing phase 49 deferred to this phase; the recipe and card tables
  // come off /api/status, which the node already reports into.
  //
  // D3: the gallery is the browser's. Object URLs in this tab, revoked when the panel re-renders,
  // gone on reload. Fetching a result CONSUMES it — that is the store's read-once rule, not a
  // console decision — so a thumbnail here is the only copy that still exists.

  let imageJobs = [];
  const imageGallery = [];

  const imageNote = (message, kind) => {
    const note = document.getElementById("image-note");
    if (!note) return;
    note.textContent = message;
    note.className = kind === "err" ? "row-msg" : "row-msg info";
  };

  const progressCell = (job) => {
    if (job.state === "queued") {
      return `<span class="progress-text">${job.queuePosition ? `#${job.queuePosition} in line` : "queued"}</span>`;
    }

    // A worker that sends no progress frames is a worker written against 3.14, and it is not
    // broken — so the cell says what it knows rather than showing a bar stuck at zero.
    if (job.step == null || !job.totalSteps) {
      return `<span class="progress-text">${escapeHtml(job.state)}</span>`;
    }

    const percent = Math.max(0, Math.min(100, Math.round((job.step / job.totalSteps) * 100)));
    return `<div class="progress">
        <div class="progress-track"><div class="progress-fill" style="width:${percent}%"></div></div>
        <span class="progress-text">${job.step}/${job.totalSteps}</span>
      </div>`;
  };

  const imageElapsed = (job) => {
    const started = Date.parse(job.createdAt);
    if (!Number.isFinite(started)) return "—";
    const ended = job.completedAt ? Date.parse(job.completedAt) : Date.now();
    return fmtSeconds(Math.max(0, (ended - started) / 1000));
  };

  const renderImageJobs = () => {
    const tbody = document.getElementById("image-jobs");
    if (!tbody) return;

    if (imageJobs.length === 0) {
      tbody.innerHTML = emptyRow("image-jobs", 9, "No image jobs. Submit one above, or POST /api/images/jobs.");
      return;
    }

    tbody.innerHTML = imageJobs.map(job => {
      const ready = job.state === "succeeded" && (job.images ?? []).length > 0;
      const warnings = (job.warnings ?? []).length > 0
        ? ` <span class="pill pill-warn">${escapeHtml(job.warnings.join(", "))}</span>` : "";

      const result = ready
        ? `${job.images.length} image(s), ${fmtBytes(job.images.reduce((sum, i) => sum + (i.bytes ?? 0), 0))}${warnings}`
        : job.error
          ? `<span class="why">${escapeHtml(job.errorCode ? `${job.errorCode}: ${job.error}` : job.error)}</span>`
          : job.reason === "delivered" ? "collected" : "—";

      const actions = [];
      if (ready) actions.push(`<button data-image-fetch="${escapeHtml(job.id)}">Fetch</button>`);
      if (!["succeeded", "failed", "cancelled", "expired"].includes(job.state)) {
        actions.push(`<button data-image-cancel="${escapeHtml(job.id)}">Cancel</button>`);
      }

      return `<tr>
          <td><code title="${escapeHtml(job.id)}">${escapeHtml(job.id.slice(0, 8))}</code></td>
          <td><code>${escapeHtml(job.model)}</code></td>
          <td>${imageStatePill(job)}</td>
          <td>${progressCell(job)}</td>
          <td>${escapeHtml(job.node ?? "—")}</td>
          <td>${imageElapsed(job)}</td>
          <td>${job.megapixelSteps ? job.megapixelSteps.toFixed(1) : "—"}</td>
          <td>${result}</td>
          <td>${actions.join(" ") || "—"}</td>
        </tr>`;
    }).join("");
  };

  const imageStatePill = (job) => {
    const kind = job.state === "succeeded" ? "pill-ok"
      : job.state === "failed" ? "pill-bad"
        : job.state === "running" ? "pill-ok"
          : "pill-warn";
    return `<span class="pill ${kind}">${escapeHtml(job.state)}</span>`;
  };

  const renderImageGallery = () => {
    const host = document.getElementById("image-gallery");
    if (!host) return;

    host.innerHTML = imageGallery.map(item => `
      <figure>
        <img src="${item.url}" alt="${escapeHtml(item.caption)}" data-image-open="${escapeHtml(item.job)}">
        <figcaption>${escapeHtml(item.caption)}</figcaption>
      </figure>`).join("");
  };

  // The three-column answer to "why can I not use that model": what the node holds, what it
  // offers, and — for everything it does not — the reason, which is the whole of phase 51 D1.
  const renderImageRecipes = (status) => {
    const tbody = document.getElementById("image-recipes");
    if (!tbody) return;

    // Phase 59, D1: one mailbox, two panels. The rows a node reports now include video recipes and
    // this table is the picture half — a clip in a table whose next column is "generate / edit" is
    // the thing phase 57 refused to ship, and it is refused here rather than upstream.
    const rows = (status?.nodes ?? []).flatMap(node =>
      (node.tools?.images ?? [])
        .filter(recipe => recipe.media !== "video")
        .map(recipe => ({ node, recipe })));

    if (rows.length === 0) {
      tbody.innerHTML = emptyRow("image-recipes", 6, "No node reports image recipes. Run the :diffusion image on a box with a card.");
      return;
    }

    tbody.innerHTML = rows.map(({ node, recipe }) => {
      const kinds = (recipe.kinds ?? []).map(k =>
        `<span class="pill pill-ok">${k === "image-edit" ? "edit" : "generate"}</span>`).join(" ");

      const why = recipe.offered ? "" : imageRecipeWhy(recipe);

      return `<tr${recipe.offered ? "" : ' class="refusal-row"'}>
          <td>${escapeHtml(node.name)}</td>
          <td><code>${escapeHtml(recipe.id)}</code></td>
          <td>${kinds || "—"}</td>
          <td><span class="why">${why}</span></td>
          <td>${recipe.vramMiB ? `${recipe.vramMiB} MiB` : "—"}</td>
          <td><code>${escapeHtml(recipe.licenseId ?? "—")}</code></td>
        </tr>`;
    }).join("");
  };

  // Each reason names the fix, because the four of them have four different ones and a bare
  // "not offered" sends everybody to the same wrong place first.
  const imageRecipeWhy = (recipe) => {
    switch (recipe.reason) {
      case "unlicensed":
        return `its licence <code>${escapeHtml(recipe.licenseId ?? "?")}</code> is not permissive and is not in Tools:Image:AcceptedLicenses` +
          (recipe.licenseUrl ? ` — <a href="${escapeHtml(recipe.licenseUrl)}" target="_blank" rel="noopener">read it</a>` : "");
      case "over-budget":
        return `it wants ${recipe.vramMiB} MiB and does not fit this node's declared Node:Vram:BudgetMiB minus its reserve`;
      case "narrowed":
        return "a coordinator profile switched it off on this node";
      case "not-ready":
        return "no worker offers it: weights still fetching, a fetch that failed, not cpuViable on a CPU-only box, or a pool that is not running — the node's log says which";
      default:
        return "";
    }
  };

  const renderImageVram = (status) => {
    const tbody = document.getElementById("image-vram");
    if (!tbody) return;

    const rows = (status?.nodes ?? []).filter(n => n.tools?.vram);

    if (rows.length === 0) {
      // Not a zero. A node with no declared budget has not measured anything and has no gate, and
      // "0 MiB" would read as "this box has no VRAM" (phase-48 D1, phase-28 D5).
      tbody.innerHTML = emptyRow("image-vram", 6, "No node declares Node:Vram:BudgetMiB. Undeclared is not zero — there is simply no gate on those boxes.");
      return;
    }

    tbody.innerHTML = rows.map(node => {
      const vram = node.tools.vram;
      const resident = (vram.resident ?? []);
      const usedMiB = resident.reduce((sum, r) => sum + (r.vramMiB ?? 0), 0);
      const free = Math.max(0, vram.budgetMiB - vram.reserveMiB - usedMiB);

      const chips = resident.map(r =>
        `<span class="pill ${r.inUse ? "pill-ok" : ""}">${escapeHtml(r.model)} ${r.vramMiB} MiB${r.inUse ? " · in use" : ""}</span>`).join(" ");

      // The worker's own reading beside the declared one, never instead of it — a disagreement is
      // the thing worth seeing, and adopting the measurement would be detecting VRAM after all.
      const measured = vram.measuredMiB
        ? `${vram.measuredMiB} MiB${Math.abs(vram.measuredMiB - vram.budgetMiB) > vram.budgetMiB * 0.1
          ? ' <span class="pill pill-warn">differs</span>' : ""}`
        : "—";

      return `<tr>
          <td>${escapeHtml(node.name)}</td>
          <td>${vram.budgetMiB} MiB</td>
          <td>${vram.reserveMiB} MiB</td>
          <td>${chips || "—"}</td>
          <td>${free} MiB</td>
          <td>${measured}</td>
        </tr>`;
    }).join("");
  };

  const imageFetch = async (path, init, retryOn401 = true) => {
    const res = await fetch(path, { ...init, headers: clientHeaders(init?.headers) });

    if (res.status === 401 && retryOn401) {
      if (!promptForClientKey("Client key required: image jobs are guarded by Auth:ApiKeys.")) return null;
      return imageFetch(path, init, false);
    }

    return res;
  };

  const refreshImageJobs = async () => {
    const res = await imageFetch("/api/images/jobs");
    if (!res) return;

    if (!res.ok) {
      imageNote(`Could not list image jobs: HTTP ${res.status}`, "err");
      return;
    }

    const body = await res.json();
    imageJobs = body.jobs ?? [];
    renderImageJobs();

    // The queue's own numbers rather than a count of the rows above: the rows are this client's,
    // and "3 waiting" is a fact about the fleet. `retainedBytes` is the one worth having on screen
    // — it is the memory the hub is holding on your behalf, and the sentence next to it is why it
    // will not grow forever.
    // Phase 56: where the bytes are held is now a configured answer, so the sentence says which one
    // it is. A panel that kept saying "in memory, gone on restart" while a directory was configured
    // would be a caveat that had quietly become false — the one thing the house voice forbids.
    const durable = (body.persistence ?? "none") !== "none";

    imageNote(
      `${body.active ?? 0} active, ${body.queued ?? 0} waiting · ` +
      `${fmtBytes(body.retainedBytes ?? 0)} held ${durable ? "in memory and on disk" : "in memory"}, ` +
      `dropped on delivery or after ${fmtSeconds(body.retentionSeconds ?? 0)}` +
      `${durable ? " — a restart no longer forgets them" : ""}. ` +
      "Thumbnails below live in this tab and vanish on reload.",
      "info");

    scheduleImagePoll();
  };

  document.getElementById("image-refresh")?.addEventListener("click", refreshImageJobs);

  document.getElementById("image-submit")?.addEventListener("click", async () => {
    const model = (document.getElementById("image-model")?.value ?? "").trim();
    const prompt = (document.getElementById("image-prompt")?.value ?? "").trim();
    const size = (document.getElementById("image-size")?.value ?? "").trim();

    if (!model || !prompt) {
      imageNote("A model and a prompt, at least. The model is a recipe id — sdxl, not a repo id.", "err");
      return;
    }

    const body = { model, prompt };
    if (size) body.size = size;

    const res = await imageFetch("/api/images/jobs", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body)
    });

    if (!res) return;

    const answer = await res.json().catch(() => ({}));

    if (!res.ok) {
      // The edge's own sentence, which names what is possible — a size outside the recipe's
      // buckets, an unknown header value, a capability nobody provides. Showing our own summary
      // instead would throw away the one message written to be acted on.
      imageNote(answer?.error?.message ?? `HTTP ${res.status}`, "err");
      return;
    }

    imageNote(`Submitted ${answer.id}. It is job-shaped: watch the row, or cancel it.`, "info");
    await refreshImageJobs();
  });

  document.getElementById("image-jobs")?.addEventListener("click", async (event) => {
    const cancelId = event.target?.getAttribute?.("data-image-cancel");
    const fetchId = event.target?.getAttribute?.("data-image-fetch");

    if (cancelId) {
      const res = await imageFetch(`/api/images/jobs/${cancelId}`, { method: "DELETE" });
      if (!res) return;

      // Best-effort, and the UI says so rather than pretending: a job cancelled at step 27 of 28
      // may still succeed, and if it does you get the image.
      imageNote(res.ok
        ? "Cancel asked for. It is cooperative — a job near the end may still finish, and you get the picture."
        : `Could not cancel: HTTP ${res.status}`, res.ok ? "info" : "err");

      await refreshImageJobs();
      return;
    }

    if (fetchId) {
      const res = await imageFetch(`/api/images/jobs/${fetchId}/content/0`);
      if (!res) return;

      if (!res.ok) {
        const body = await res.json().catch(() => ({}));
        imageNote(body?.error?.message ?? `HTTP ${res.status}`, "err");
        await refreshImageJobs();
        return;
      }

      const projection = res.headers.get("X-InferHub-Image-Projection") ?? "flat";
      const url = URL.createObjectURL(await res.blob());

      imageGallery.unshift({ job: fetchId, url, caption: `${fetchId.slice(0, 8)} · ${projection}` });

      // Bounded, and the bound is the tab's memory rather than a policy: past a handful the object
      // URLs are revoked so a long console session does not hold every picture it ever fetched.
      while (imageGallery.length > 8) URL.revokeObjectURL(imageGallery.pop().url);

      renderImageGallery();
      imageNote(projection === "equirectangular"
        ? "Fetched. It is equirectangular — put the job id in the 360° viewer below to look around it."
        : "Fetched. It is in this tab only: the hub dropped its copy on delivery.", "info");

      await refreshImageJobs();
    }
  });

  // Clicking a thumbnail sends it to the viewer, which picks its renderer from the projection the
  // worker declared rather than from the aspect ratio.
  document.getElementById("image-gallery")?.addEventListener("click", (event) => {
    const job = event.target?.getAttribute?.("data-image-open");
    if (!job) return;
    const input = document.getElementById("pano-job");
    if (input) input.value = job;
    document.getElementById("pano-load")?.click();
  });

  // A job with a step counter changes several times a second on a fast recipe, and once every few
  // seconds on a slow one — so the panel polls only while something is actually in flight, and
  // stops when the list goes quiet. It is deliberately NOT wired into the status poll: that runs
  // whether or not anybody has given the console a client key, and a background 401 prompt every
  // few seconds would be unusable.
  let imagePoll = null;

  const scheduleImagePoll = () => {
    const busy = imageJobs.some(job => !["succeeded", "failed", "cancelled", "expired"].includes(job.state));

    if (!busy) {
      if (imagePoll) { clearTimeout(imagePoll); imagePoll = null; }
      return;
    }

    if (imagePoll) return;

    imagePoll = setTimeout(async () => {
      imagePoll = null;
      await refreshImageJobs();
    }, 1500);
  };

  // ---------------------------------------------------------------- Video (phase 59, D4)
  //
  // This panel speaks OpenAI's own Videos dialect for everything a client can do — POST /v1/videos,
  // GET /v1/videos/{id}/content, DELETE to cancel — because that dialect is asynchronous by
  // construction and is what a customer's SDK calls. The console therefore exercises the real
  // surface rather than an admin shortcut. Enumeration is the one thing it refuses (501, and it
  // says why), so the listing alone comes from /api/videos/jobs.
  //
  // No gallery, for the images panel's reason and one more: a clip is tens of megabytes and the
  // store's read-once rule means the copy in this tab is the only one left.

  let videoJobs = [];
  let videoObjectUrl = null;

  const videoNote = (message, kind) => {
    const note = document.getElementById("video-note");
    if (!note) return;
    note.textContent = message;
    note.className = kind === "err" ? "row-msg" : "row-msg info";
  };

  const renderVideoJobs = () => {
    const tbody = document.getElementById("video-jobs");
    if (!tbody) return;

    if (videoJobs.length === 0) {
      tbody.innerHTML = emptyRow("video-jobs", 9, "No video jobs. Submit one above, or POST /v1/videos.");
      return;
    }

    tbody.innerHTML = videoJobs.map(job => {
      const clip = (job.images ?? [])[0];
      const ready = job.state === "succeeded" && clip;

      const warnings = (job.warnings ?? []).length > 0
        ? ` <span class="pill pill-warn">${escapeHtml(job.warnings.join(", "))}</span>` : "";

      const result = ready
        ? `${fmtBytes(clip.bytes ?? 0)}${warnings}`
        : job.error
          ? `<span class="why">${escapeHtml(job.errorCode ? `${job.errorCode}: ${job.error}` : job.error)}</span>`
          : job.reason === "delivered" ? "collected" : "—";

      // The measured duration, not the one that was asked for: a recipe offers 6 and produces
      // 6.125 because 49 frames at 8 fps is what the model can do (57 D5, 58 D7).
      const measured = clip?.seconds
        ? `${clip.seconds.toFixed(3)} s${clip.size ? ` · ${escapeHtml(clip.size)}` : ""}`
        : "—";

      const actions = [];
      if (ready) actions.push(`<button data-video-fetch="${escapeHtml(job.id)}">Fetch</button>`);
      if (!["succeeded", "failed", "cancelled", "expired"].includes(job.state)) {
        actions.push(`<button data-video-cancel="${escapeHtml(job.id)}">Cancel</button>`);
      }

      return `<tr>
          <td><code title="${escapeHtml(job.id)}">${escapeHtml(job.id.slice(0, 8))}</code></td>
          <td><code>${escapeHtml(job.model)}</code></td>
          <td>${imageStatePill(job)}</td>
          <td>${progressCell(job)}</td>
          <td>${escapeHtml(job.node ?? "—")}</td>
          <td>${imageElapsed(job)}</td>
          <td>${measured}</td>
          <td>${result}</td>
          <td>${actions.join(" ") || "—"}</td>
        </tr>`;
    }).join("");
  };

  // The video half of the one recipe mailbox. Same four reasons, and one of them is expected
  // rather than broken: wan-t2v-14b-720p over-budget on a 24 GB card is the ceiling doing its job,
  // which is why the sentence for it names the card and not a mistake.
  const renderVideoRecipes = (status) => {
    const tbody = document.getElementById("video-recipes");
    if (!tbody) return;

    const rows = (status?.nodes ?? []).flatMap(node =>
      (node.tools?.images ?? [])
        .filter(recipe => recipe.media === "video")
        .map(recipe => ({ node, recipe })));

    if (rows.length === 0) {
      tbody.innerHTML = emptyRow("video-recipes", 6, "No node reports video recipes. They ship in the :diffusion image — a node running an older one reports none.");
      return;
    }

    tbody.innerHTML = rows.map(({ node, recipe }) => `
        <tr${recipe.offered ? "" : ' class="refusal-row"'}>
          <td>${escapeHtml(node.name)}</td>
          <td><code>${escapeHtml(recipe.id)}</code></td>
          <td>${recipe.offered ? '<span class="pill pill-ok">yes</span>' : '<span class="pill pill-warn">no</span>'}</td>
          <td><span class="why">${recipe.offered ? "" : imageRecipeWhy(recipe)}</span></td>
          <td>${recipe.vramMiB ? `${recipe.vramMiB} MiB` : "—"}</td>
          <td><code>${escapeHtml(recipe.licenseId ?? "—")}</code></td>
        </tr>`).join("");
  };

  const refreshVideoJobs = async () => {
    const res = await imageFetch("/api/videos/jobs");
    if (!res) return;

    if (!res.ok) {
      videoNote(`Could not list video jobs: HTTP ${res.status}`, "err");
      return;
    }

    const body = await res.json();
    videoJobs = body.jobs ?? [];
    renderVideoJobs();

    // One queue, so these are the fleet's numbers and not video's — a panel that reported a
    // video-only depth would be describing a queue that does not exist (47 D1).
    const durable = (body.persistence ?? "none") !== "none";

    videoNote(
      `${body.active ?? 0} active, ${body.queued ?? 0} waiting in the one job queue · ` +
      `${fmtBytes(body.retainedBytes ?? 0)} held ${durable ? "in memory and on disk" : "in memory"}, ` +
      `dropped on delivery or after ${fmtSeconds(body.retentionSeconds ?? 0)}. ` +
      "A render is minutes; fetching a clip consumes it.",
      "info");

    scheduleVideoPoll();
  };

  document.getElementById("video-refresh")?.addEventListener("click", refreshVideoJobs);

  document.getElementById("video-submit")?.addEventListener("click", async () => {
    const model = (document.getElementById("video-model")?.value ?? "").trim();
    const prompt = (document.getElementById("video-prompt")?.value ?? "").trim();
    const size = (document.getElementById("video-size")?.value ?? "").trim();
    const seconds = (document.getElementById("video-seconds")?.value ?? "").trim();

    if (!model || !prompt) {
      videoNote("A model and a prompt, at least. The model is a recipe id — wan-t2v-1.3b, not a repo id.", "err");
      return;
    }

    // v3.149 (phase 188): a picture to start from goes as OpenAI's own multipart field, input_reference.
    // Without one the request is the JSON it always was.
    const picture = document.getElementById("video-picture")?.files?.[0];
    let res;

    if (picture) {
      const form = new FormData();
      form.append("model", model);
      form.append("prompt", prompt);
      if (size) form.append("size", size);
      if (seconds) form.append("seconds", seconds);
      form.append("input_reference", picture);
      res = await imageFetch("/v1/videos", { method: "POST", body: form });
    } else {
      const body = { model, prompt };
      if (size) body.size = size;
      if (seconds) body.seconds = Number(seconds);

      res = await imageFetch("/v1/videos", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body)
      });
    }

    if (!res) return;

    const answer = await res.json().catch(() => ({}));

    if (!res.ok) {
      // The edge's own sentence again: a duration outside the recipe's list is refused NAMING the
      // list, and a size off the /16 grid names the grid. Summarising either would throw away the
      // only message written to be acted on.
      videoNote(answer?.error?.message ?? `HTTP ${res.status}`, "err");
      return;
    }

    videoNote(`Submitted ${answer.id}. Minutes, not seconds — the row updates while it runs.`, "info");
    await refreshVideoJobs();
  });

  document.getElementById("video-jobs")?.addEventListener("click", async (event) => {
    const cancelId = event.target?.getAttribute?.("data-video-cancel");
    const fetchId = event.target?.getAttribute?.("data-video-fetch");

    // The dialect's own id, which is what both routes below take: /api/videos/jobs reports the raw
    // job id, and /v1/videos speaks `video_<hex>`.
    const identifier = (id) => (id.startsWith("video_") ? id : `video_${id.replace(/-/g, "")}`);

    if (cancelId) {
      const res = await imageFetch(`/v1/videos/${identifier(cancelId)}`, { method: "DELETE" });
      if (!res) return;

      videoNote(res.ok
        ? "Cancel asked for. It is cooperative — the worker answers and keeps its weights, so a job near the end may still finish."
        : `Could not cancel: HTTP ${res.status}`, res.ok ? "info" : "err");

      await refreshVideoJobs();
      return;
    }

    if (fetchId) {
      videoNote("Fetching — a clip is tens of megabytes.", "info");

      const res = await imageFetch(`/v1/videos/${identifier(fetchId)}/content`);
      if (!res) return;

      if (!res.ok) {
        const body = await res.json().catch(() => ({}));
        videoNote(body?.error?.message ?? `HTTP ${res.status}`, "err");
        await refreshVideoJobs();
        return;
      }

      // One clip at a time, and the previous object URL is revoked rather than left holding tens of
      // megabytes in a tab somebody leaves open all day.
      if (videoObjectUrl) URL.revokeObjectURL(videoObjectUrl);
      videoObjectUrl = URL.createObjectURL(await res.blob());

      const stage = document.getElementById("video-stage");
      const player = document.getElementById("video-player");
      if (stage) stage.style.display = "";
      if (player) player.src = videoObjectUrl;

      videoNote("Fetched. It is in this tab only: the hub dropped its copy on delivery.", "info");
      await refreshVideoJobs();
    }
  });

  // Slower than the images poll on purpose. A video job reports a step every several seconds at
  // best, and polling a four-minute render at 1.5 s buys nothing but requests.
  let videoPoll = null;

  const scheduleVideoPoll = () => {
    const busy = videoJobs.some(job => !["succeeded", "failed", "cancelled", "expired"].includes(job.state));

    if (!busy) {
      if (videoPoll) { clearTimeout(videoPoll); videoPoll = null; }
      return;
    }

    if (videoPoll) return;

    videoPoll = setTimeout(async () => {
      videoPoll = null;
      await refreshVideoJobs();
    }, 5000);
  };

  // ---------------------------------------------------------------- 360° viewer (phase 49)
  //
  // The one rule here: the renderer is chosen from `X-InferHub-Image-Projection`, never from the
  // aspect ratio. A 2048×1024 photograph and a 2048×1024 panorama are indistinguishable as pixels,
  // and guessing gets one of them wrong every time — which is exactly why the worker declares it
  // and the header carries it to the one request that has no JSON to read it from.

  let pano = null;
  let panoObjectUrl = null;

  const panoNote = (message, kind) => {
    const note = document.getElementById("pano-note");
    if (!note) return;
    note.textContent = message;
    note.className = kind === "err" ? "row-msg" : "row-msg info";
  };

  const panoViewer = () => {
    if (!pano) {
      const canvas = document.getElementById("pano-canvas");
      if (!canvas || !window.InferHubPano) return null;
      pano = window.InferHubPano.mount(canvas);
      if (pano.reason) panoNote(pano.reason, "err");
    }
    return pano;
  };

  const panoLoad = async () => {
    const viewer = panoViewer();
    if (!viewer) return;

    const raw = (document.getElementById("pano-job")?.value ?? "").trim();
    const index = Math.max(0, Number(document.getElementById("pano-index")?.value ?? 0) | 0);

    if (!raw) {
      panoNote("Give it a job id, or a URL to any equirectangular image.", "err");
      return;
    }

    // A bare id addresses this hub's own job; anything else is taken at face value, so a panorama
    // hosted anywhere can be checked in the same viewer without a round trip through the fleet.
    const isJobId = /^[0-9a-f-]{36}$/i.test(raw);
    const url = isJobId ? `/api/images/jobs/${raw}/content/${index}` : raw;

    try {
      let projection = "flat";
      let source = url;

      if (isJobId) {
        const res = await fetch(url, { headers: clientHeaders() });

        if (res.status === 401) {
          if (!promptForClientKey("Client key required: image jobs are guarded by Auth:ApiKeys.")) return;
          return panoLoad();
        }

        if (!res.ok) {
          const body = await res.json().catch(() => ({}));
          throw new Error(body?.error?.message ?? `HTTP ${res.status}`);
        }

        projection = res.headers.get("X-InferHub-Image-Projection") ?? "flat";

        if (panoObjectUrl) URL.revokeObjectURL(panoObjectUrl);
        panoObjectUrl = URL.createObjectURL(await res.blob());
        source = panoObjectUrl;
      } else {
        projection = "equirectangular";
      }

      const size = await viewer.load(source);
      const equirectangular = projection === "equirectangular";
      viewer.setFlat(!equirectangular);

      const dimensions = size ? `${size.width}×${size.height}` : "loaded";

      panoNote(
        equirectangular
          ? `${dimensions}, equirectangular — drag to look, scroll to zoom, arrow keys when focused.`
          : `${dimensions}, projection "${projection}" — shown flat, because it is not a panorama.`,
        "info");
    } catch (err) {
      panoNote(err.message, "err");
    }
  };

  document.getElementById("pano-load")?.addEventListener("click", panoLoad);
  document.getElementById("pano-job")?.addEventListener("keydown", (event) => {
    if (event.key === "Enter") panoLoad();
  });
  document.getElementById("pano-reset")?.addEventListener("click", () => panoViewer()?.reset());
  document.getElementById("pano-flat")?.addEventListener("click", (event) => {
    const viewer = panoViewer();
    if (!viewer) return;
    const flat = event.currentTarget.dataset.on !== "1";
    event.currentTarget.dataset.on = flat ? "1" : "0";
    event.currentTarget.classList.toggle("primary", flat);
    viewer.setFlat(flat);
  });

  setKey(null);
  refreshProfiles();
  pollStatusNow();
  statusPollHandle = setInterval(pollStatusNow, STATUS_POLL_MS);
  ensureNodesPolling();
  loadQuota().catch(() => {});
  quotaPollHandle = setInterval(() => loadQuota().catch(() => {}), QUOTA_POLL_MS);
  streamLoop();
})();
