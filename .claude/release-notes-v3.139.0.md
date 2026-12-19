# InferHub v3.139.0: work is checked

Phase 178, the fourth of the community track. Until now a community machine was paid for any answer with token counts behind
it: one that answered with a smaller model, or with nonsense, earned as much as one that did the work. Now the coordinator checks,
and what a machine earned waits for that check before it is written. Off by default.

**This release does not hide a request.** The machine that answers one still sees its prompt and its answer, and a second
opinion sends the same request to one of the operator's own machines.

## Turning it on

```jsonc
"Community": {
  "Enabled": true,
  "Checking": {
    "Enabled": true,
    "KnownAnswers": [ { "Model": "llama3.1:8b", "Prompt": "What is the capital of Australia? One word.", "Expect": [ "Canberra" ] } ]
  }
}
```

## What changed

- **Earnings wait.** What an answer earned waits `Community:Checking:UncheckedMinutes` (10) before it reaches the book. While it
  waits, the payer's points for it are held, not spent. `GET /api/admin/community` shows what waits per account.
- **Known answers.** Each community machine that holds a model named in `KnownAnswers` is asked one of its questions about every
  `ProbeMinutes` (30), at temperature 0, sent like any other job. The answer must contain one of the `Expect` words (whole words,
  any case). These questions are paid to nobody. The admin API shows how many questions there are per model, never the questions.
- **Second opinions.** `SecondOpinionShare` (0.05) of community answers is asked again of one of the operator's **own** machines
  that holds the model, at most `SecondOpinionsAtOnce` (2) at a time, and the two answers are compared: embeddings by cosine
  (`EmbedAgreement`, 0.95), text by the words both share (`TextAgreement`, 0.5). Text is compared only when the request asked for
  `temperature: 0`, because two honest sampled answers differ.
- **A failed check** drops everything the machine's account still has waiting (its payers get those points back) and gives the
  account no community work for `BenchMinutes` (60). An answer it still finishes while benched earns nothing and costs nothing.
  The owner sees why in `GET /api/control/status` → `community.benchedUntil`, `community.benchedFor`: a model and a kind, never a
  request. A busy, slow or offline machine has not failed a check.
- **The book has no new kind of line.** An earning that a check took back was never written.
- A graceful stop pays what waits; a crash loses it, and charges nobody for it.

## Upgrading

Nothing changes until `Community:Checking:Enabled=true`: answers are paid when they arrive and no question is sent. A book from
3.138 opens unchanged. A node before 3.139 works with a checking coordinator; it is just not told why it gets no work.

## Checked live

From source, over a real CPU-only Ollama (`qwen2.5:0.5b`): a coordinator that charges points and checks, the operator's own node,
an honest guest, and **a cheating guest** — a real 3.139 node over a fake Ollama that lists `qwen2.5:0.5b` and answers
"lorem ipsum" with token counts. 16 checks passed:

- Every request at temperature 0 was routed to the cheat first. Two second opinions from the operator's node disagreed (the other
  six answers were not asked: two at a time, and the operator's CPU was slower than the cheat). The cheat was benched for "a second
  opinion on qwen2.5:0.5b (chat)", had nothing waiting and nothing written, and the payer had been charged nothing.
- The cheat's own control API showed the reason. After the bench, every answer came from the honest guest; six second opinions
  agreed with it, its points waited, and the payer held exactly that amount.
- The coordinator was **killed**: what waited was gone, the payer still had all 100 points, and the bench was forgotten.
- Restarted with one known answer ("capital of France", expects Paris) and `ProbeMinutes: 1`: the honest guest answered it, the
  cheat did not and was benched for it. The question did not appear anywhere in the admin API, and the book had no line for the cheat.

**The published images.** `ghcr.io/dev-art-solutions/inferhub-coordinator:3.139.0` and `inferhub-node:3.139.0` (revision `11ed6dc`),
run as containers with the book on a named volume, over the same Ollama and the same fake: the same 16 checks passed. Between the
two halves the coordinator was **stopped gracefully** (`docker stop`) instead of killed, and what had waited was written: the honest
guest's points were exactly what had waited, and the payer's and the guest's points added up to the grant.

The test suite passed: Shared 644, Coordinator 1 329 (59 skipped), Mesh 665 (3 skipped), Desktop 36. Node: 846 passed and the two
`ChatGptBackendTests` that fail only on this machine when the coordinator's `appsettings.json` was edited; CI runs them clean.

## Not established

- **A machine that can tell checks from work.** A known-answer question is not paid, and may be asked again; a node that learns the
  questions can pass them. Sampled text is never compared. Keep the list private and change it.
- **Points that already waited out their check are not taken back.** A cheat that is caught loses only what still waits.
- **A close stand-in model** — a smaller model of the same family — may agree above the thresholds. They were not measured
  against one.
- **A model only community machines hold** is checked by known answers alone: there is no machine of the operator to ask.
- **Thresholds on other hardware.** The agreement measured here was between two machines on one Ollama, so identical. Two GPUs, or
  a CPU and a GPU, may differ more at temperature 0; 0.5 of shared words is meant to leave room for that, and was not measured.
- A restart forgets who is benched.
- Everything ran on one PC. **Points are not money.**
