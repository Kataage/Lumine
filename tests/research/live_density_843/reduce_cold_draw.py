"""Read Dec21 cold-wave evidence with optional exact per-attempt IImage.Draw."""
from collections import Counter, defaultdict
import argparse
import json
import math
from pathlib import Path

from reduce_cold_wave import BASE, TARGETS, demand, find_tile, is_fresh, matching_attempt, on_own_epoch, collect as collect_cold

ASSIGNED_BLANK = "matching_assignment_and_geometry_before_tick_but_first_blank"


def bounds(rect):
    return rect is not None and all(math.isfinite(rect[k]) for k in ("X", "Y", "Width", "Height")) and (
        rect["Width"] > 0 and rect["Height"] > 0)


def exact_copy(draw, asset, tile):
    return draw["AssetId"] == asset and draw["Index"] == tile["Index"] and (
        draw["SourceRevision"] == tile["SourceRevision"] and draw["AttemptId"] == tile["AssignedAttemptId"]
        and draw["LayoutEpoch"] == tile["LayoutEpoch"] and draw["SessionEpoch"] == tile["SessionEpoch"])


def first_draw_phase(frame, stamp):
    if stamp < frame["RenderStartTicks"]:
        return "prior_to_explicit_tick"
    if stamp < frame["BeforeReadTicks"]:
        return "during_explicit_tick_before_read"
    if stamp <= frame["AfterReadTicks"]:
        return "during_raster_read_order_ambiguous"
    return "only_after_first_read"


def classify_draw(frame, asset, tile, attempts, draws):
    demand(is_fresh(frame), "stale frame used for Draw attribution")
    c = next(c for c in frame["Cells"] if c["ExpectedId"] == asset)
    demand(c["State"] == "blank", "Draw blank classifier requires blank exact sampled pixel")
    after = find_tile(frame["AfterReadGeometry"], asset)
    if not (tile.get("HasDiagnosticDrawWrapper") is True and len(after) == 1 and
            after[0].get("HasDiagnosticDrawWrapper") is True):
        return {"Verdict": "wrapper_not_proven_for_live_attempt"}

    assignment = max((e["Ticks"] for e in matching_attempt(attempts, tile, asset, frame["RenderStartTicks"])
                      if e["Kind"] == "ImageSourceAssigned" and e["MatchedImageSource"]), default=None)
    demand(assignment is not None, "wrapped mounted attempt lacks exact CPU assignment")
    exact = [d for d in draws if exact_copy(d, asset, tile)]
    usable = [d for d in exact if d["AssignmentSealedAtDraw"] and not d["WasSuperseded"] and on_own_epoch(d)]
    demand(len(usable) <= 1, "more than one valid first Draw for exact wrapper")
    meta = {"ExcludedDrawWitnesses": len(exact) - len(usable)}
    if not usable:
        return {"Verdict": "no_matching_wrapped_draw_observed_by_read", **meta}
    draw = usable[0]
    demand(draw["Ticks"] >= assignment, "sealed Draw precedes matched Image.Source assignment")
    demand(bounds(draw["SourceRect"]) and bounds(draw["DestinationRect"]), "invalid actual Draw rectangles")
    phase = first_draw_phase(frame, draw["Ticks"])
    # This is a witness of the CPU callback's passed rectangle. It is not
    # a historic clip, command-list/scene inclusion, or a GPU-present fence.
    image = tile["ImageBounds"]
    x, y = c["X"] + .5 - image["X"], c["Y"] + .5 - image["Y"]
    dst = draw["DestinationRect"]
    covers = dst["X"] <= x < dst["X"] + dst["Width"] and dst["Y"] <= y < dst["Y"] + dst["Height"]
    verdict = (
        "matching_draw_before_read_but_pixel_blank"
        if covers and phase in ("prior_to_explicit_tick", "during_explicit_tick_before_read")
        else "matching_earlier_draw_rectangle_does_not_cover_sample"
        if phase in ("prior_to_explicit_tick", "during_explicit_tick_before_read")
        else "draw_timed_from_read_onward_not_evidence_for_first_frame"
    )
    return {"Verdict": verdict, "DrawPhase": phase, "DrawTicks": draw["Ticks"],
            "AssignmentTicks": assignment, "DrawDestinationIncludesImageLocalSample": covers,
            "DrawSourceRect": draw["SourceRect"], "DrawDestinationRect": draw["DestinationRect"], **meta}


def collect(a):
    first = collect_cold(a)
    trace = a["exact_cold_draws"]
    demand(trace and trace["BaselineRevision"] == BASE and trace["Dropped"] == 0 and trace["PendingWrites"] == 0,
           "Draw trace missing, truncated or wrong baseline")
    demand(trace["StopwatchFrequency"] == a["TickFrequency"], "Draw clock mismatch")
    attempts, draws = defaultdict(list), defaultdict(list)
    events = trace["Events"]
    demand(events, "no wrapped Draw observations; trace not validated")
    exact_keys = set()
    for d in events:
        demand(d["AssetId"] in TARGETS and d["Index"] + 1 == d["AssetId"] and d["AttemptId"] > 0 and
               d["Ticks"] > 0 and isinstance(d["AssignmentSealedAtDraw"], bool) and isinstance(d["WasSuperseded"], bool),
               "invalid or noncanonical Draw event")
        key = (d["AssetId"], d["SourceRevision"], d["AttemptId"], d["LayoutEpoch"], d["SessionEpoch"])
        demand(key not in exact_keys, "duplicate Draw publication for one attempt")
        exact_keys.add(key)
        draws[d["AssetId"]].append(d)
    demand(any(d["AssignmentSealedAtDraw"] and not d["WasSuperseded"] and on_own_epoch(d) for d in events),
           "no current sealed Draw positive control")
    for e in a["exact_cold_attempts"]["Events"]:
        attempts[e["AssetId"]].append(e)
    steps = {s["Generation"]: s for s in a["steps"]}
    for row in first["rows"]:
        if row["Verdict"] != ASSIGNED_BLANK:
            continue
        asset, tile = row["Id"], row["LiveTile"]
        verdict = classify_draw(steps[row["Generation"]]["First"], asset, tile, attempts[asset], draws[asset])
        if "DrawTicks" in verdict:
            verdict["RelativeToTickMs"] = round(
                1000 * (verdict["DrawTicks"] - row["FirstTick"]) / a["TickFrequency"], 3)
        row["DrawAttribution"] = verdict
    first["draw_events"] = len(events)
    first["draw_counts_among_assigned_geometry_blank"] = Counter(
        r["DrawAttribution"]["Verdict"] for r in first["rows"] if "DrawAttribution" in r)
    first["draw_positive_controls"] = sum(
        d["AssignmentSealedAtDraw"] and not d["WasSuperseded"] and on_own_epoch(d) for d in events)
    first["draw_interpretation"] = "IImage.Draw CPU callback only; not scene composition, render inclusion or GPU present"
    return first


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("json_path", type=Path)
    args = parser.parse_args()
    print(json.dumps(collect(json.loads(args.json_path.read_text(encoding="utf-8-sig"))), ensure_ascii=False,
                     indent=2, sort_keys=True))
