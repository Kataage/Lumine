"""List every first-render outcome and compare matched exploratory pairs."""
import argparse
from collections import Counter
import json
from pathlib import Path


def pre_input_classification(m, steps):
    """Attribute only observable readiness boundaries, not causal speed effects."""
    p = m["provider"]
    by_id = {}
    for event in p["Requests"]:
        by_id.setdefault(event["Id"], []).append(event)
    counts = Counter()
    for step in steps:
        t = 1000 * (step["input_ticks"] - p["OriginTicks"]) / p["Frequency"]
        missed = set(step["blank_ids"] + step["unknown_ids"] + step["wrong_ids"])
        for asset in missed:
            records = [e for e in by_id.get(asset, []) if e["StartMs"] <= t]
            if asset not in step["logical_unready_ids"]:
                label = "logical_ready_but_raster_missing_or_wrong"
            elif any(e["Status"] in (0,1) and e["StartMs"] + e["DurationMs"] <= t for e in records):
                label = "source_completed_before_input_not_proof_of_decoded_bitmap"
            elif any(e["StartMs"] + e["DurationMs"] > t for e in records):
                label = "source_in_flight_at_input"
            elif any(e["Status"] < 0 for e in records):
                label = "source_cancelled_or_failed_before_input"
            else:
                label = "no_prior_source_request_recorded"
            counts[label] += 1
    return dict(counts)

def reduce(report):
    entries = {}
    for run in report["runs"]:
        if run["error"]:
            continue
        m = run["measurement"]
        item = dict(arm=run["arm"], column_count=m["columns"])
        for ds, direction in (("forward",1),("reverse",-1)):
            s = [e for e in m["steps"] if int(e["direction"]) == direction]
            item[ds] = dict(
                exposed=sum(len(e["expected_ids"]) for e in s),
                first_blank=sum(len(e["blank_ids"]) for e in s),
                first_wrong=sum(len(e["wrong_ids"]) for e in s),
                first_unknown=sum(len(e.get("unknown_ids", [])) for e in s),
                settled_blank=sum(len(e["settled_blank_ids"]) for e in s),
                settled_wrong=sum(len(e["settled_wrong_ids"]) for e in s),
                settled_unknown=sum(len(e.get("settled_unknown_ids", [])) for e in s),
                reused=sum(len(e["warm_ids"]) for e in s),
                missing_phase=pre_input_classification(m, s),
                max_settle_ms=max((e["settled_ms"] for e in s), default=None))
        entries.setdefault(run["scenario"],{}).setdefault(run["pair"],[]).append(item)
    return dict(fixture_integrity=report.get("fixture_integrity_after_all_runs"),
                successful=sum(not r["error"] for r in report["runs"]),
                failed=sum(bool(r["error"]) for r in report["runs"]), scenarios=entries,
                historical_red="49533406559: 7/7 vs 5/7; not cleared by this diagnostic")

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("summary", type=Path)
    args = parser.parse_args()
    print(json.dumps(reduce(json.loads(args.summary.read_text(encoding="utf-8"))), indent=2))
