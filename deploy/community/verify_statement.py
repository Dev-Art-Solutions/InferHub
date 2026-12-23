#!/usr/bin/env python3
"""Check an InferHub coordinator's statements (phase 182) without the coordinator.

What a settlement program, a node's owner or anybody else needs before trusting a line:

  verify_statement.py statements FILE [--fingerprint FP]
      statements as GET /api/community/statements answers them, or statements.jsonl: each signed by its key (one key for all,
      and that key's fingerprint when you give the one you expect), numbered from where the file starts, no time between two.
  verify_statement.py proof FILE [--fingerprint FP]
      an answer of .../statements/{n}/proof: the statement is signed, and the line reaches its root.
  verify_statement.py book POINTS_JSONL STATEMENTS_FILE
      the book itself: every entry follows the one before (175 D4), and every statement's hash, root and account count are what
      the entries up to its seq add up to.
  verify_statement.py selftest
      the fixed vectors the C# tests check too (tests/InferHub.Tests.Shared/CommunityStatementTests.cs).

Needs the 'cryptography' package for the signatures (pip install cryptography); 'book' and 'selftest' need nothing.
Exit code 0 when everything checked holds, 1 with the first thing that does not. A statement proves what was signed, not that it was
fair, and points are not money.
"""
import base64
import hashlib
import json
import sys
from datetime import datetime

GENESIS = "0" * 64


def fields(name, *values):
    """The bytes a hash or a signature covers: the name, then |<utf-8 length>:<value> for each field (HashedFields.cs)."""
    out = name
    for v in values:
        s = str(v)
        out += "|" + str(len(s.encode("utf-8"))) + ":" + s
    return out.encode("utf-8")


def ms(text):
    return int(round(datetime.fromisoformat(text.replace("Z", "+00:00")).timestamp() * 1000))


def leaf_hash(account, micro, withdrawn):
    return hashlib.sha256(b"\x00" + fields("inferhub-statement-leaf-v1", account, micro, withdrawn)).hexdigest()


def node(left, right):
    return hashlib.sha256(b"\x01" + bytes.fromhex(left) + bytes.fromhex(right)).hexdigest()


def root(leaves):
    level = [leaf_hash(*l) for l in leaves]
    if not level:
        return GENESIS
    while len(level) > 1:
        level = [node(level[i], level[i + 1]) if i + 1 < len(level) else level[i] for i in range(0, len(level), 2)]
    return level[0]


def entry_hash(e):
    w = e.get("work")
    extra = [w["model"], w["kind"], w["requests"], w["promptTokens"], w["generatedTokens"]] if w else []
    return hashlib.sha256(fields("inferhub-points-v1", e["seq"], ms(e["at"]), e["type"], e["from"], e["to"], e["microPoints"],
                                 *extra, e["previous"])).hexdigest()


def fingerprint(key_b64):
    return hashlib.sha256(base64.b64decode(key_b64)).hexdigest()[:32]


def signed(s):
    from cryptography.exceptions import InvalidSignature
    from cryptography.hazmat.primitives import hashes, serialization
    from cryptography.hazmat.primitives.asymmetric import ec
    from cryptography.hazmat.primitives.asymmetric.utils import encode_dss_signature

    data = fields("inferhub-statement-v1", s["number"], s["key"], ms(s["start"]), ms(s["end"]), s["seq"], s["bookHash"], s["root"],
                  s["accounts"], s["issued"], s["withdrawn"], ms(s["at"]))
    sig = base64.b64decode(s["signature"])  # r and s side by side (IEEE P1363), as .NET signs
    der = encode_dss_signature(int.from_bytes(sig[:32], "big"), int.from_bytes(sig[32:], "big"))
    try:
        serialization.load_der_public_key(base64.b64decode(s["key"])).verify(der, data, ec.ECDSA(hashes.SHA256()))
        return True
    except InvalidSignature:
        return False


def read_statements(path):
    text = open(path, encoding="utf-8").read().strip()
    if text.startswith("{") and "\n" not in text:
        doc = json.loads(text)
        return doc["statements"] if "statements" in doc else [doc]
    return [json.loads(line) for line in text.splitlines() if line.strip()]


def fail(why):
    print("NO  " + why)
    sys.exit(1)


def check_statements(items, expected=None):
    previous = None
    for s in items:
        if not signed(s):
            fail(f"statement {s['number']} does not match its signature")
        if expected and fingerprint(s["key"]) != expected:
            fail(f"statement {s['number']} is signed by {fingerprint(s['key'])}, not {expected}")
        if previous:
            if s["key"] != previous["key"]:
                fail(f"statement {s['number']} is signed with another key")
            if s["number"] != previous["number"] + 1:
                fail(f"statement {s['number']} follows statement {previous['number']}")
            if ms(s["start"]) != ms(previous["end"]):
                fail(f"statement {s['number']} does not start where statement {previous['number']} ended")
            if s["seq"] < previous["seq"]:
                fail(f"statement {s['number']} covers fewer entries than statement {previous['number']}")
        previous = s
    print(f"ok  {len(items)} statement(s), signed by {fingerprint(items[0]['key']) if items else '-'}")


def check_proof(doc, expected=None):
    s, leaf = doc["statement"], doc["leaf"]
    check_statements([s], expected)
    h = leaf_hash(leaf["account"], leaf["microPoints"], leaf["withdrawn"])
    for step in doc["proof"]:
        h = node(step["hash"], h) if step["left"] else node(h, step["hash"])
    if h != s["root"]:
        fail(f"the line for {leaf['account']} does not reach the root of statement {s['number']}")
    print(f"ok  {leaf['account']} had {leaf['microPoints']} micro-points and had withdrawn {leaf['withdrawn']} "
          f"at entry {s['seq']} (statement {s['number']}, {s['end']})")


def check_book(book_path, statements_path):
    statements = read_statements(statements_path)
    balances, last_seq, last_hash, at = {}, 0, GENESIS, 0
    with open(book_path, encoding="utf-8") as f:
        entries = [json.loads(line) for line in f if line.endswith("\n") and line.strip()]

    for s in statements:
        while last_seq < s["seq"]:
            if at == len(entries):
                fail(f"statement {s['number']} covers entry {s['seq']}, and the book ends at entry {last_seq}")
            e = entries[at]
            at += 1
            if e["seq"] != last_seq + 1 or e["previous"] != last_hash or e["microPoints"] <= 0 or entry_hash(e) != e["hash"]:
                fail(f"entry {e['seq']} does not follow the entry before it, or was changed")
            b, w = balances.get(e["from"], (0, 0))
            balances[e["from"]] = (b - e["microPoints"], w + (e["microPoints"] if e["type"] == "withdraw" else 0))
            b, w = balances.get(e["to"], (0, 0))
            balances[e["to"]] = (b + e["microPoints"], w)
            last_seq, last_hash = e["seq"], e["hash"]
        leaves = [(a, b, w) for a, (b, w) in sorted(balances.items(), key=lambda kv: kv[0].encode("utf-8"))]
        if last_hash != s["bookHash"]:
            fail(f"the book has another entry {s['seq']} than statement {s['number']} signed")
        if root(leaves) != s["root"] or len(leaves) != s["accounts"]:
            fail(f"the balances at entry {s['seq']} are not the ones statement {s['number']} signed")
    print(f"ok  the book agrees with {len(statements)} statement(s), through entry {last_seq}")


def selftest():
    a, b, c = ("a", 5, 0), ("b", -5, 2), ("c", 0, 0)
    assert leaf_hash(*a) == hashlib.sha256(b"\x00inferhub-statement-leaf-v1|1:a|1:5|1:0").hexdigest()
    assert root([a, b, c]) == node(node(leaf_hash(*a), leaf_hash(*b)), leaf_hash(*c))
    assert root([]) == GENESIS
    print("ok  selftest")


if __name__ == "__main__":
    args = sys.argv[1:]
    fp = args[args.index("--fingerprint") + 1] if "--fingerprint" in args else None
    if not args or args[0] not in ("statements", "proof", "book", "selftest"):
        print(__doc__)
        sys.exit(2)
    if args[0] == "selftest":
        selftest()
    elif args[0] == "statements":
        check_statements(read_statements(args[1]), fp)
    elif args[0] == "proof":
        check_proof(json.load(open(args[1], encoding="utf-8")), fp)
    else:
        check_book(args[1], args[2])
