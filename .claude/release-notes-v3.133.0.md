# InferHub v3.133.0: a busy model gets one more copy of its weights

Phase 172. When every node serving a model is busy, the auto-scaler can now put the model's weights on one more
node, and delete them there once nobody uses them. A node's owner decides whether it takes the copy.

## Upgrading

Nothing to change. Nothing is copied without `AutoScaling:Enabled`, `AutoScaling:Replicate:Enabled` and a model
listed in `AutoScaling:Replicate:Models`.

## What changed

**`AutoScaling:Replicate`, on the coordinator:**

```json
"AutoScaling": {
  "Enabled": true, "DryRun": false, "PressureThreshold": 5,
  "Replicate": {
    "Enabled": true,
    "Models": [ "qwen2.5:*" ],
    "MaxReplicas": 3,
    "MaxConcurrentPulls": 1,
    "RemoveIdleCopies": true
  }
}
```

- **When a model needs a copy.** A request that finds every node serving its model busy (at its cap, or with no free
  slot) counts as demand. `PressureThreshold` of them in one tick means the model needs another copy.
- **Only listed models.** `Models` names them exactly, or by a prefix ending in `*`. An empty list copies nothing.
  A model that no node has is never downloaded because someone asked for it.
- **A disabled copy that is already on a disk is used first.** It is enabled, as scale-out has done since v3.41.
- **The node's owner decides.** The coordinator asks the least busy node without a copy the same question as the
  console's *Check fit → Install*. It sends the pull only if the node agrees. `Node:Management:AllowFromHub`,
  `MaxModelGiB`, `KeepFreeGiB` and the node's own estimate of whether the model fits all apply. A node that says no
  is not asked again for `CooldownMinutes`, and the next node is asked instead.
- **Limits.** `MaxReplicas` counts the copies on disk plus the pulls still running. `MaxConcurrentPulls` limits
  pulls across the whole fleet. A pull that never reports an end, because its node left or `PullTimeoutMinutes`
  passed, stops counting.
- **Removing copies.** With `RemoveIdleCopies`, a copy the scaler placed is deleted after `ScaleIn:IdleMinutes` with
  no requests, as long as another node still serves the model. A copy it did not place is never deleted.
- **What it placed is kept in memory only.** After a coordinator restart, those copies count as ordinary ones and are
  never removed.

`GET /api/admin/autoscaling` shows the settings, the pulls running, the copies placed and the last 50 decisions,
each with its reason. The audit log records `model.replicate:<model>` and `model.remove-copy:<model>` by `auto-scaler`.

Scale-in now counts a placed copy as idle from when it arrived, not from when the coordinator started.

## Checked live

From source: a coordinator and two nodes, each over its own CPU-only Ollama. Only the first node had
`smollm:135m`; each node ran one job at a time.

- Eight requests at once. Three found the node busy within one tick, and the coordinator asked the second node. That
  node agreed (88 MiB on disk) and finished the pull in 8 s. The next round of requests also ran on it.
- After two minutes with no requests (`IdleMinutes=2` for the test), the copy on the second node was deleted. The
  first node's own copy stayed.
- With `AllowFromHub=false` on the second node, the next burst was answered with the owner's reason and nothing
  was pulled.

**The published images.** The `/app` of `inferhub-coordinator:3.133.0` and `inferhub-node:3.133.0` was taken
from GHCR (revision `59db845`) and run natively in the same setup. It went the same way: five requests found the
holder busy, the second node installed the model in 10 s and took requests, and the copy was deleted two idle
minutes later.

Tests: 3 431 passed, 83 skipped.

## Not established

- **Only Ollama models.** `Replicate:Engine` can name another engine, but no llama.cpp or Hugging Face copy was
  tried. Neither were tool models.
- **Only two nodes.** The order with several candidates and the `MaxConcurrentPulls` wait are covered by tests, not
  by a live fleet.
- **A sealed node** would pull through the hub's relay, as any install does. This was not tried.
- **In a cluster**, each member scales the nodes connected to it. That was not tried either.
