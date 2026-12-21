"""Pair exact-ID raster cells with current mounted tile and exact attempt events."""
import argparse
from collections import Counter, defaultdict
import json
from pathlib import Path

TARGETS = set(range(25, 37))
BASE = "7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc"
LEASES = {"ForegroundLeaseAcquired", "ReusedLeaseAcquired"}
STARTED, THUMB, ASSIGNED = "ForegroundAttemptStarted", "ForegroundThumbnailReady", "ImageSourceAssigned"


def demand(ok, reason):
    if not ok:
        raise ValueError(reason)


def is_fresh(frame):
    return frame is not None and frame["ObservedToken"] == frame["ExpectedToken"] and frame["Cells"] is not None


def find_tile(sample, asset_id):
    return [t for t in sample["Tiles"] if t["Index"] == asset_id - 1] if sample is not None else []


def clip_contains(rect, x, y):
    return rect is not None and rect["Width"] > 0 and rect["Height"] > 0 and (
        rect["X"] <= x + .5 < rect["X"] + rect["Width"] and rect["Y"] <= y + .5 < rect["Y"] + rect["Height"])


def on_own_epoch(event):
    return (event.get("CurrentLayoutEpoch", event["LayoutEpoch"]) == event["LayoutEpoch"] and
            event.get("CurrentSessionEpoch", event["SessionEpoch"]) == event["SessionEpoch"])


def matching_attempt(events, tile, asset, tick):
    return [e for e in events if e["AssetId"] == asset and e["Index"] == tile["Index"] and
            e["AttemptId"] == tile["AttemptId"] and e["LayoutEpoch"] == tile["LayoutEpoch"] and
            e["SessionEpoch"] == tile["SessionEpoch"] and e["Ticks"] <= tick and on_own_epoch(e) and
            (tile["SourceRevision"] is None or e.get("SourceRevision") == tile["SourceRevision"])]


def diagnose(frame, asset, events):
    if not is_fresh(frame):
        return "stale_or_missing_first", None
    cell = next(c for c in frame["Cells"] if c["ExpectedId"] == asset)
    if cell["State"] != "blank":
        return f"first_{cell['State']}", None
    pre = find_tile(frame["BeforeRenderGeometry"], asset)
    post = find_tile(frame["AfterReadGeometry"], asset)
    if not pre:
        return "not_mounted_before_tick", None
    if len(pre) != 1 or len(post) > 1:
        return "ambiguous_mounted_index", None
    t = pre[0]
    if t["AssetId"] not in (None, asset):
        return "mismatched_bound_asset", t
    if t["AttemptId"] is None:
        return "mounted_attempt_not_identified_before_tick", t
    current = matching_attempt(events, t, asset, frame["RenderStartTicks"])
    kinds = {e["Kind"] for e in current}
    if any(e in kinds for e in ("Cancelled", "Superseded", "Faulted")):
        return "attempt_cancelled_superseded_or_faulted", t
    if not LEASES & kinds:
        if THUMB in kinds:
            return "decoded_bitmap_lease_not_acquired_before_tick", t
        if STARTED in kinds:
            return "thumbnail_source_not_ready_before_tick", t
        return "no_current_attempt_start_before_tick", t
    if not any(e["Kind"] == ASSIGNED and e["MatchedImageSource"] for e in current):
        return "lease_acquired_assignment_not_observed_before_tick", t
    if not t["HasImageSource"] or t["AssetId"] != asset or t.get("AssignedAttemptId") != t["AttemptId"]:
        return "assigned_trace_disagrees_with_live_source", t
    # A source-less Avalonia Image can legitimately have zero bounds.
    # Check prerequisites first; zero-sized empty image is not a layout bug.
    if not (t["IsArrangeValid"] and t["IsVisible"] and
            clip_contains(t["ImageBounds"], cell["X"], cell["Y"]) and
            clip_contains(t["ViewportClip"], cell["X"], cell["Y"])):
        return "assigned_image_not_arranged_at_expected_pixel_before_tick", t
    if len(post) != 1 or any(post[0].get(k) != t.get(k) for k in (
        "Index", "AssetId", "SourceRevision", "AttemptId", "AssignedAttemptId",
        "LayoutEpoch", "SessionEpoch", "ImageBounds", "ViewportClip"
    )) or not post[0]["HasImageSource"] or not post[0]["IsArrangeValid"]:
        return "geometry_or_assignment_changed_across_read", t
    return "matching_assignment_and_geometry_before_tick_but_first_blank", t


def next_fresh_observation(steps, current_index, asset):
    for j in range(current_index, len(steps)):
        step = steps[j]
        if asset not in step["ExpectedIds"]:
            break
        frames = (("later", step["Later"]),) if j == current_index else (
            ("first", step["First"]), ("later", step["Later"]))
        for phase, frame in frames:
            if not is_fresh(frame):
                continue
            tile = next(c for c in frame["Cells"] if c["ExpectedId"] == asset)
            if tile["State"] == "correct":
                before = find_tile(frame["BeforeRenderGeometry"], asset)
                binding = before[0] if len(before) == 1 else None
                return {"Generation": step["Generation"], "Phase": phase, "FrameTicks": frame["BeforeReadTicks"],
                        "Attempt": binding["AssignedAttemptId"] if binding else None,
                        "LayoutEpoch": binding["LayoutEpoch"] if binding else None,
                        "SessionEpoch": binding["SessionEpoch"] if binding else None}
    return None


def collect(a):
    tr = a["exact_cold_attempts"]
    demand(a["mode"] == "fixed" and a["start_condition"] == "immediate" and a["pre_burst"]["PollCount"] == 1,
           "wrong (non-immediate or non-Grid1) arm")
    demand(a["cad_ms"] == 50 and a["later_at_ms"] == 25 and a["drained"] and a["drain_ms"] >= 10000,
           "changed route/idle protocol or undrained sample")
    demand(a["geometry_verified"] and a["columns"] == 6 and a["provider"]["Count"] == 96,
           "wrong geometry or fixture")
    demand(tr and tr["BaselineRevision"] == BASE and tr["Dropped"] == 0 and tr["PendingWrites"] == 0,
           "wrong, incomplete or overflowed trace")
    demand(tr["StopwatchFrequency"] == a["TickFrequency"], "trace clock mismatch")
    steps = a["steps"]
    route = [1] * 8 + [-1] * 8 + [1] * 6 + [-1] * 6
    demand([s["Direction"] for s in steps] == route, "invalid wheel sequence")
    trace_by_id = defaultdict(list)
    for event in tr["Events"]:
        demand(event["Index"] + 1 == event["AssetId"] and event["AttemptId"] > 0,
               "attempt did not identify exactly one synthetic asset")
        trace_by_id[event["AssetId"]].append(event)
    seen = set()
    observations = []
    for j, s in enumerate(steps):
        ids = TARGETS.intersection(s["NeverVisibleIds"]) - seen
        if not ids:
            continue
        demand(s["Direction"] == 1, "unexpected first appearance on reverse leg")
        seen.update(ids)
        for name in ("Raw", "First", "Later"):
            f = s[name]
            if f is None:
                continue
            before, after = f["BeforeRenderGeometry"], f["AfterReadGeometry"]
            demand(s["InputTicks"] <= before["BeginTicks"] <= before["EndTicks"] <= f["RenderStartTicks"] <=
                   f["BeforeReadTicks"] <= f["AfterReadTicks"] <= after["BeginTicks"] <= after["EndTicks"],
                   "geometry samples did not bracket raster")
            demand(all(b["BeginTicks"] <= t["Ticks"] <= b["EndTicks"] for b in (before, after) for t in b["Tiles"]),
                   "tile timestamp outside bounded snapshot")
        for asset in sorted(ids):
            f = s["First"]
            verdict, tile = diagnose(f, asset, trace_by_id[asset])
            later = next_fresh_observation(steps, j, asset)
            if later is not None:
                later["SameAttemptAsFirst"] = (
                    tile["AttemptId"] == later["Attempt"] and tile["LayoutEpoch"] == later["LayoutEpoch"] and
                    tile["SessionEpoch"] == later["SessionEpoch"]
                    if tile is not None and later["Attempt"] is not None else None
                )
            delta = None if later is None else round(
                1000 * (later["FrameTicks"] - f["BeforeReadTicks"]) / a["TickFrequency"], 3)
            timeline = [] if tile is None or tile["AttemptId"] is None else sorted(
                matching_attempt(trace_by_id[asset], tile, asset, 2**63 - 1), key=lambda e: e["Ticks"])
            observations.append({"Id": asset, "Generation": s["Generation"], "Verdict": verdict,
                                 "FirstTick": f["RenderStartTicks"], "FirstBeforeRead": f["BeforeReadTicks"],
                                 "FirstAfterRead": f["AfterReadTicks"], "LiveTile": tile,
                                 "AttemptEventsRelativeToFirstTickMs": [
                                     {"Kind": e["Kind"], "Milliseconds": round(
                                         1000 * (e["Ticks"] - f["RenderStartTicks"]) / a["TickFrequency"], 3)}
                                     for e in timeline],
                                 "ScheduledLaterVerdict": (diagnose(s["Later"], asset, trace_by_id[asset])[0]
                                                           if s["Later"] is not None else "deadline_skipped"),
                                 "SubsequentCorrectRaster": later, "SinceFirstSampleMs": delta})
    demand(seen == TARGETS, "incomplete exact targets across first-wave exposures")
    return {"diagnostic_only": True, "rows": observations,
            "category_counts": Counter(i["Verdict"] for i in observations), "event_counts": Counter(e["Kind"] for e in tr["Events"]),
            "all_targets": len(observations), "drained": a["drained"], "drain_ms": a["drain_ms"]}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("json_path", type=Path)
    args = parser.parse_args()
    print(json.dumps(collect(json.loads(args.json_path.read_text(encoding="utf-8-sig"))), indent=2, sort_keys=True))
