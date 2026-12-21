# InferHub v3.141.0: names stay home

Phase 180, the sixth of the community track. Until now a machine of another owner read a request exactly as it was written. Now the
sender can ask that names, addresses and numbers leave the operator's machines only as placeholders, and reads the answer with the values
put back. Nothing to turn on: the sender asks for it per request.

**This release replaces what it recognises; it does not make a request anonymous.** The topic is always visible, and a name nothing
recognised goes as it was written.

## Using it

```
POST /api/chat   X-InferHub-Community: accept   X-InferHub-Names: keep   X-InferHub-Names-Words: Ivan Petrov, Acme
```

The machine that answers is sent `Write to NAME_1 (EMAIL_1) that NAME_2 owes him AMOUNT_1.` and the caller reads its answer with
`Ivan Petrov`, the email and the amount back in place.

## What changed

- **Replaced where the request leaves home.** The coordinator puts the placeholders in at the moment a job goes to a community machine.
  The operator's own nodes and a configured cloud provider get the text as it is. One request keeps one map: the same value is the same
  placeholder in every message of it.
- **What is found.** The sender's own words (`X-InferHub-Names-Words`, comma-separated, percent-encoded where not ASCII), whole words in any
  case; emails, links, IBANs (with a correct check), card numbers (with a correct check digit), phone numbers that start with `+`, `0` or
  `(`, IPv4 addresses, amounts next to a currency, and numbers of five digits or more. Dates, years and small counts stay.
- **A finder at home.** With `Community:Names:FinderModel`, a model on one of the operator's own nodes reads the request first and names the
  people, organisations and places in it. A name counts only where it stands in the text. If no such node can answer, or it gives no list,
  the request is not sent (`503`).
- **Answers come back whole, streams included.** The end of a streamed piece that may be the start of a placeholder waits for the next
  piece; the order of the text is the node's, and the stream still ends once.
- **Every chat route, batches, text jobs and scattered documents.** On an embedding the header is a `400`: a vector of placeholders is not
  the vector asked for.
- `POST /api/community/names {"text"}` shows what a machine of another owner would be sent, and sends it to nobody.
- The values are held while the request runs and are never written down or logged. `GET /api/admin/community` counts requests, values
  replaced and finder calls; `GET /api/community` says which patterns are used and whether a finder runs, not which model.
- New settings: `Community:Names:Find` (all patterns), `FinderModel` (none), `FinderSeconds` (60), `FinderMaxChars` (32 000).

## Upgrading

Nothing changes for a request without the new headers. Nodes need no update: the placeholders are ordinary text to them.

## Checked live

From source, over a real CPU-only Ollama: a coordinator, two guests holding `qwen2.5:0.5b`, and the operator's own node holding only the
finder, `gemma:2b`, so every chat left home. Every node reached Ollama through a recording proxy that parsed what its engine was sent.
17 checks passed:

- Without the header, a guest's engine was sent every one of the eight test strings — `Elena`, `Dimitrova`, `Георги`, an email, a
  phone number, an IBAN, a card number and an amount (this is what shows the recorder can see them).
- With it, a guest's engine was sent `NAME_1 (EMAIL_1, PHONE_1) owes AMOUNT_1 to NAME_2; her IBAN is IBAN_1 and card CARD_1. Petar Kolev
  from PLACE_1 will call her.` — none of the eight values — and the caller read the model's copy with all of them back, Cyrillic included.
- The same through `/v1/chat/completions` as a stream of 62 pieces: no value left, none of the placeholders reached the caller, one
  `[DONE]`.
- The finder ran on the operator's node and never on a guest's. The preview sent nothing. An embedding with the header and a wrong value
  were refused. The admin counts carried no value.
- With the operator's node stopped, a request with `keep` was a `503` and no guest was sent anything.

The same 17 checks passed on the published images (`inferhub-coordinator:3.141.0`, `inferhub-node:3.141.0`, revision `0ad7c21`), in
containers on the same PC, with the same results: the same placeholders sent, the same values back, 62 streamed pieces.

**The finder missed a name.** `gemma:2b` found `Plovdiv`, but not `Petar Kolev`, who went to the guest as written. A small model on CPU is a
weak finder; the sender's own list is the part that is certain.

The test suite here: Shared 644, Coordinator 1 374 (59 skipped), Mesh 667 (3 skipped), Desktop 36. Node: 846 passed and the two
`ChatGptBackendTests` that fail only on this machine when the coordinator's `appsettings.json` was edited; CI ran the whole suite green.

## Not established

- **How well a finder finds.** One small model, one text: it missed a person. We did not measure any model's recall.
- **What the topic and the rest tell.** "NAME_1 owes AMOUNT_1 to NAME_2" still says that somebody owes somebody. We did not measure what
  can be guessed from what remains.
- **Formats the patterns miss.** A phone number written `555-123-4567`, an address with no finder, a nickname: sent as they are.
- **Three machines were one computer**: this shows what each engine was sent, not how it behaves across real networks.
