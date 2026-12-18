"""Summarize exact first exposures; don't call a software-ready tile rendered."""
import argparse
import json
from pathlib import Path
from summarize_burst import measure, require

IDS = set(range(31, 37))

def observe(d):
    measure(d)
    p = d["pre_burst"]
    require(set(p["TargetIds"]) == IDS and not p["AnchorIntersectingIds"], "wrong cohort")
    require(d["mode"] == "fixed", "different viewport route")
    exact = p["BeforeFirstInput"]
    require(exact and exact["Ticks"] <= d["steps"][0]["InputTicks"], "no matching first-input witness")
    resident = {r["Id"] for r in exact["Entries"] if r["HasBitmap"] and r["DescriptorId"] == r["Id"]}
    events = (d["exact_tile_trace"] or {}).get("Events", [])
    if d["exact_tile_trace"] is not None:
        require(d["exact_tile_trace"]["Dropped"] == 0 and d["exact_tile_trace"]["StopwatchFrequency"] == d["TickFrequency"],
                "invalid traced clock/retention")
    out = []
    for s in d["steps"]:
        f = s["First"]
        require(s["InputTicks"] <= f["RenderStartTicks"] <= f["BeforeReadTicks"] <= f["AfterReadTicks"], "invalid render clock")
        expected = set(s["NeverVisibleIds"]) & IDS
        if not expected:
            continue
        paints = {c["ExpectedId"]: c["State"] for c in f["Cells"] or []}
        for asset in sorted(expected):
            # This ordering describes the render-tick request, not a GPU-present
            # fence; platform compositor commits may queue before this tick.
            matched = [e for e in events if e["AssetId"] == asset and e["Kind"] == 4 and e["MatchedImageSource"]]
            prior = [e for e in matched if e["Ticks"] <= f["RenderStartTicks"]]
            witness = max(prior, key=lambda e: e["Ticks"]) if prior else min(matched, key=lambda e: e["Ticks"], default=None)
            first = witness["Ticks"] if witness else None
            out.append(dict(asset=asset, generation=s["Generation"],
                pre_first_input_resident=asset in resident,
                first=paints.get(asset, "stale"), warm=s["FirstReadinessBeforeRaster"] is not None
                        and asset in s["FirstReadinessBeforeRaster"]["WarmIds"],
                assignment_before_render_tick=(first <= f["RenderStartTicks"]) if first is not None else None,
                closest_assignment_vs_tick_ms=round((first-f["RenderStartTicks"])*1000/d["TickFrequency"],3) if first is not None else None,
                tile_epoch=witness["TileEpoch"] if witness else None,
                lease_sequence=witness["LeaseSequence"] if witness else None,
                input_lateness_ms=round(s["LatenessMs"],2)))
    require({x["asset"] for x in out} == IDS and len(out) == len(IDS), "incomplete exact cohort")
    return dict(condition=d["start_condition"], condition_met=p["ResidentConditionMet"],
                first_input_resident=sorted(resident), wait_ms=round(p["WaitElapsedMs"],2),
                trace=d["exact_tile_trace"] is not None, exposures=out, drained=d["drained"])

if __name__ == "__main__":
    ap=argparse.ArgumentParser(description=__doc__)
    ap.add_argument("files", type=Path, nargs="+")
    args=ap.parse_args()
    print(json.dumps([observe(json.loads(f.read_text(encoding="utf-8"))) for f in args.files], indent=2))
