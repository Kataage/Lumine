"""Score one split of the #843 real-illustration pilot, without selecting radii."""
import argparse
import collections
import hashlib
import json
from pathlib import Path

ORDINARY = {"byte_exact", "lossless_reencode", "rendition"}
DERIVED = {"geometry_derivative"}
EXACT = {"identical", "different", "unavailable", "budget", "changed", "busy"}


def object_without_duplicate_keys(items):
    result = {}
    for key, value in items:
        if key in result:
            raise ValueError(f"duplicate JSON key: {key}")
        result[key] = value
    return result


def load(path):
    return json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=object_without_duplicate_keys)


def score(oracle, runs, split, k, policy_hash):
    available = {key: image for key, image in oracle["images"].items() if image["split"] == split}
    if runs["split"] != split or runs["fixture_version"] != oracle["version"]:
        raise ValueError("incompatible input corpus or split")
    if runs["policy_sha256"] != policy_hash or len(policy_hash) != 64:
        raise ValueError("policy bytes differ from the recorded run")
    labels = collections.defaultdict(dict)
    for row in oracle["pairs"]:
        q, c, label = row["query"], row["candidate"], row["label"]
        if q in available:
            if c not in available or q == c or c in labels[q]:
                raise ValueError("invalid oracle labels")
            labels[q][c] = label
    if set(runs["queries"]) != set(labels):
        raise ValueError("missing or unexpected queries")
    if set(runs["analysis"]) != set(available) or runs["total"] != len(available):
        raise ValueError("analysis roster is missing an image or leaking across splits")
    non_ready = collections.Counter(x for x in runs["analysis"].values() if x != "Stored")
    if runs["ready"] != len(available) - sum(non_ready.values()):
        raise ValueError("ready coverage and recorded analysis disagree")
    cannot_query = collections.Counter()
    saw = {"near": collections.Counter(), "geometry": collections.Counter()}
    totals = collections.Counter()
    unjudged = collections.Counter()
    seen_labels = collections.Counter()
    exact_unknown = collections.Counter()
    missed_exact, false_identical = [], []
    for q, truth in sorted(labels.items()):
        totals.update(truth.values())
        result = runs["queries"][q]
        for mode in ("near", "geometry"):
            ranked = result[mode]
            status = result[mode + "_status"]
            if status != "Compared":
                cannot_query[f"{mode}:{status}"] += 1
                if ranked:
                    raise ValueError(f"incomplete {mode} returned candidates for {q}")
            if (not isinstance(ranked, list) or len(ranked) > 64 or len(ranked) != len(set(ranked))
                    or q in ranked or not set(ranked) <= set(available)):
                raise ValueError(f"invalid {mode} result for {q}")
            for c in ranked[:k]:
                if c in truth:
                    saw[mode][truth[c]] += 1
                    seen_labels[mode] += 1
                else:
                    unjudged[mode] += 1
        exact = result["exact"]
        if set(exact) != set(truth) or not set(exact.values()) <= EXACT:
            raise ValueError(f"exact verification matrix incomplete for {q}")
        for c, status in exact.items():
            expected = "identical" if truth[c] == "byte_exact" else "different"
            if status not in {"identical", "different"}:
                exact_unknown[status] += 1
            elif status == "identical" and expected == "different":
                false_identical.append((q, c))
            elif status == "different" and expected == "identical":
                missed_exact.append((q, c))
    modes = {}
    for mode, positives in (("near", ORDINARY), ("geometry", DERIVED)):
        tp = sum(saw[mode][key] for key in positives)
        positive_total = sum(totals[key] for key in positives)
        modes[mode] = dict(
            positive_hits=tp, positive_judged=positive_total,
            judged_top_k=seen_labels[mode], unjudged_top_k=unjudged[mode],
            hits_by_label=dict(saw[mode]), judged_labels=dict(totals),
        )
    return dict(split=split, k=k, policy_sha256=policy_hash, queries=len(labels),
                coverage=dict(total=runs["total"], ready=runs["ready"], non_ready=dict(non_ready),
                              failed_queries=dict(cannot_query)), modes=modes, exact=dict(judged=sum(totals.values()), unknown=dict(exact_unknown),
                    false_identical=false_identical, missed_exact=missed_exact))


def main():
    a = argparse.ArgumentParser(description=__doc__)
    a.add_argument("oracle", type=Path)
    a.add_argument("runs", type=Path)
    a.add_argument("policy", type=Path)
    a.add_argument("--split", choices=("calibration", "holdout"), required=True)
    a.add_argument("-k", type=int, default=10)
    opt = a.parse_args()
    if not 1 <= opt.k <= 64:
        a.error("k outside supported range")
    policy_hash = hashlib.sha256(opt.policy.read_bytes()).hexdigest()
    fixture_hash = hashlib.sha256(opt.oracle.read_bytes()).hexdigest()
    runs = load(opt.runs)
    if runs.get("fixture_sha256") != fixture_hash:
        a.error("result was not produced for the supplied oracle bytes")
    result = score(load(opt.oracle), runs, opt.split, opt.k, policy_hash)
    print(json.dumps(result, indent=2, sort_keys=True))
    exact = result["exact"]
    if exact["false_identical"] or exact["missed_exact"] or exact["unknown"]:
        raise SystemExit(2)  # incomplete evidence is not an exact-verification pass
    if result["coverage"]["failed_queries"] or result["coverage"]["non_ready"]:
        raise SystemExit(3)  # provisional output; incomplete ranking coverage


if __name__ == "__main__":
    main()
