"""Join frozen Viewer admission and real Image-pipeline outcomes using only numeric evidence."""
import argparse
from collections import Counter, defaultdict
import json
from pathlib import Path

ROLES = ("direct", "other_source", "near_preferred_source", "near_opposite_source",
         "far_preferred_source", "far_opposite_source", "bitmap_preferred_near",
         "bitmap_preferred_far", "bitmap_opposite_near", "bitmap_opposite_far", "bitmap_idle")
STAGES = ("create", "coalesce", "replace_interactive", "enter", "success",
          "cancel_provider", "cancel_before_admission", "failure")
STATES = {0: "native_generation", 1: "encoded_hit", -1: "failed", -2: "cancelled"}
TERMINALS = {4, 5, 6, 7}
KEY_IDS = set(range(31, 37))


def ensure(condition, reason):
    if not condition:
        raise ValueError(reason)


def collect(doc):
    trace = doc["source_attribution"]
    provider = doc["provider"]
    ensure(trace["Dropped"] == 0 and trace["Events"], "trace truncated or missing")
    ensure(trace["Frequency"] == doc["TickFrequency"] == provider["Frequency"], "trace clock mismatch")
    ensure(doc["drained"] and doc["geometry_verified"] and len(doc["steps"]) == 28, "diagnostic didn't settle")
    events = trace["Events"]
    ensure([e["Sequence"] for e in events] == list(range(1, len(events) + 1)), "sequence gap")
    ensure(all(a["Ticks"] <= b["Ticks"] for a, b in zip(events, events[1:])), "time inversion")

    by_request = defaultdict(list)
    for e in events:
        ensure(e["Request"] > 0 and e["Id"] > 0 and e["Revision"] > 0, "invalid source identity")
        ensure(0 <= e["Role"] < len(ROLES) and 0 <= e["Stage"] < len(STAGES), "unknown role or stage")
        by_request[e["Request"]].append(e)
    outcomes = {}
    for p in provider["Requests"]:
        ensure(p["Session"] == trace["Session"] and p["Request"] not in outcomes and p["Request"] > 0,
               "ambiguous provider token")
        outcomes[p["Request"]] = p

    rolestage, roleoutcome, coalesces, duplicates = Counter(), Counter(), Counter(), Counter()
    starts, joined = {}, []
    for req, rows in by_request.items():
        start = rows[0]
        ensure(start["Stage"] in (0, 2), "request without origin")
        starts[req] = start
        terminals = [e for e in rows if e["Stage"] in TERMINALS]
        enters = [e for e in rows if e["Stage"] == 3]
        ensure(len(terminals) == 1 and len(enters) <= 1, "bad lifetime event count")
        terminal = terminals[0]
        ensure(all((e["Id"], e["Revision"], e["Epoch"], e["Role"]) ==
                   (start["Id"], start["Revision"], start["Epoch"], start["Role"])
                   for e in rows if e["Stage"] != 1), "worker identity drift")
        for e in rows:
            role = ROLES[e["Role"]]
            rolestage[role + "/" + STAGES[e["Stage"]]] += 1
            if e["Stage"] == 1:
                coalesces[role + "→" + ROLES[start["Role"]]] += 1
        if not enters:
            ensure(req not in outcomes and terminal["Stage"] == 6, "lost provider outcome")
            continue
        ensure(req in outcomes, "admission without exact outcome")
        p = outcomes.pop(req)
        enter = enters[0]
        ensure((p["Id"], p["Revision"], p["Priority"]) == (enter["Id"], enter["Revision"], enter["Priority"]),
               "exact provider correlation mismatched")
        ensure(p["Status"] in STATES and terminal["Stage"] == {0: 4, 1: 4, -1: 7, -2: 5}[p["Status"]],
               "outcome and request result disagree")
        roleoutcome[ROLES[start["Role"]] + "/" + STATES[p["Status"]]] += 1
        joined.append((enter, terminal, p))

    ensure(not outcomes, "orphaned provider outcome")
    for e in starts.values():
        old = e["ReplacedRequest"]
        if e["Stage"] == 2:
            ensure(old in starts and starts[old]["Id"] == e["Id"], "wrong replacement linkage")
        else:
            ensure(old is None, "ordinary request reported as replacement")

    # Duplicates here are strictly encoded hits after an earlier completed
    # successful provider touch of the same immutable source revision.
    # We retain cross-epoch repeats separately; they are not necessarily waste.
    successful_history = defaultdict(list)
    near_then_bitmap = []
    for e, end, p in sorted(joined, key=lambda r: r[0]["Sequence"]):
        key = (e["Id"], e["Revision"])
        candidates = [prev for prev, closed in sorted(successful_history[key], key=lambda r: r[1])
                      if closed < e["Sequence"]]
        if p["Status"] == 1 and candidates:
            prev = candidates[-1]
            domain = "same_epoch" if prev["Epoch"] == e["Epoch"] else "cross_epoch"
            duplicates[f"{domain}/{ROLES[prev['Role']]}→{ROLES[e['Role']]}"] += 1
            near = [p for p in candidates if p["Epoch"] == e["Epoch"] and p["Role"] in (2, 3)]
            if near and e["Role"] in (6, 7, 8, 9, 10):
                near_then_bitmap.append({"Id": e["Id"], "Revision": e["Revision"], "Epoch": e["Epoch"],
                    "PriorNear": near[-1]["Request"], "Bitmap": e["Request"], "Role": ROLES[e["Role"]]})
        if p["Status"] in (0, 1):
            successful_history[key].append((e, end["Sequence"]))
    return {"route": 28, "drained": doc["drained"], "admitted": len(joined), "counted_events": len(events),
            "outcomes_by_creator": roleoutcome, "stages_by_caller": rolestage, "coalesces": coalesces,
            "completed_encoded_revisits": duplicates, "same_epoch_near_then_bitmap_encoded_hits": near_then_bitmap,
            "same_epoch_near_then_bitmap_target_31_36": [d for d in near_then_bitmap if d["Id"] in KEY_IDS],
            "foreground_promotions_before_native": sum(
                e["Priority"] == 1 and starts[e["Request"]]["Priority"] == 2 for e, _, _ in joined),
            "no_release_qualification": True}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("file", type=Path)
    args = parser.parse_args()
    print(json.dumps(collect(json.loads(args.file.read_text(encoding="utf-8"))), indent=2, sort_keys=True))
