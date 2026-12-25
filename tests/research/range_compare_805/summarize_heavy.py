"""Validate evidence integrity and summarize; no timing/blank release gates."""
import argparse
from collections import Counter
import json
import math
from pathlib import Path


ROUTE = [1] * 8 + [-1] * 8 + [1] * 6 + [-1] * 6
STATES = {"blank", "correct", "unknown", "wrong"}


def require(valid, reason):
    if not valid:
        raise ValueError(reason)


def frame_evidence(frame, token, expected):
    require(frame["ExpectedToken"] == token, "unexpected planned marker")
    cells = frame["Cells"]
    require((cells is not None) == (frame["ObservedToken"] == token),
            "stale raster mislabelled as fresh or fresh raster lost")
    if cells is not None:
        require([cell["ExpectedId"] for cell in cells] == expected, "raster ID coverage mismatch")
        for cell in cells:
            require(cell["State"] in STATES, "unrecognized raster classification")
            require((cell["State"] == "correct") == (cell["ExpectedId"] == cell["ObservedId"]),
                    "asset ID and raster label disagree")
    return cells


def measure(doc):
    steps = doc["steps"]
    require(doc["mode"] in ("fixed", "switch", "dense") and doc["version"] == 1, "wrong harness")
    require(doc["initial_columns"] == (9 if doc["mode"] in ("switch", "dense") else 6), "wrong initial mode")
    require(doc["columns"] == (9 if doc["mode"] == "dense" else 6) and doc["cad_ms"] == 50 and doc["later_at_ms"] == 25, "wrong geometry/cadence")
    require(doc["min_visible_px"] == 24 and len(steps) == len(ROUTE), "incomplete sample")
    require(doc["drain_ms"] >= 10_000, "early drain snapshot")
    require(doc["geometry_verified"], "anchor geometry changed")
    require(doc["provider"]["Count"] == 96 and 20_000_000 <= doc["provider"]["MinimumBytes"]
            <= doc["provider"]["MaximumBytes"] <= 21_000_000 and doc["provider"]["MaxHeight"] == 256,
            "wrong fixture")
    init = frame_evidence(doc["initial"], 0, [cell["ExpectedId"] for cell in doc["initial"]["Cells"] or []])
    init_rows = [c for c in init or [] if c["ExpectedId"] <= 2 * doc["initial_columns"]]
    require(len(init_rows) == 2 * doc["initial_columns"] and all(c["State"] == "correct" for c in init_rows),
            "initial fixture color calibration failed")
    previous = set(doc["top_ids"])
    seen = previous | {c["ExpectedId"] for c in init}
    fresh = Counter()
    missing = Counter()
    stats = Counter()
    offset = 0.0
    for i, (step, direction) in enumerate(zip(steps, ROUTE, strict=True), 1):
        require(step["Generation"] == i and step["Direction"] == direction, "lost wheel notch")
        require(math.isclose(step["TargetMs"] - steps[0]["TargetMs"], (i - 1) * 50),
                "not fixed cadence")
        require(step["InputMs"] >= step["TargetMs"] and
                math.isclose(step["LatenessMs"], step["InputMs"] - step["TargetMs"]), "invalid input timestamps")
        offset += direction * 50
        require(abs(step["Offset"] - offset) < 1, "wrong gallery wheel offset")
        ids = step["ExpectedIds"]
        current, new, never = set(ids), set(step["NewIds"]), set(step["NeverVisibleIds"])
        require(current and new == current - previous and never == current - seen, "geometry ID attribution mismatch")
        require(len(ids) == len(current), "duplicate geometrical ID")
        previous = current
        seen |= current
        require((step["Later"] is None) == (step["LaterReadiness"] is None), "missing later timing")
        for name, token in (("Raw", 2 * i), ("First", 2 * i), ("Later", 2 * i + 1)):
            snap = step[name]
            if snap is None:
                require(name == "Later", "missing mandatory raster")
                missing[name] += 1
                continue
            require(snap["AtMs"] >= step["InputMs"], "frame before input")
            cells = frame_evidence(snap, token, ids)
            if cells is None:
                missing[name + "Stale"] += 1
                continue
            fresh[name] += 1
            sign = "forward" if direction > 0 else "reverse"
            for cell in cells:
                state, asset = cell["State"], cell["ExpectedId"]
                stats[f"{name}/{sign}/all/{state}"] += 1
                if asset in new:
                    stats[f"{name}/{sign}/new/{state}"] += 1
                if asset in never:
                    stats[f"{name}/{sign}/never_visible/{state}"] += 1
    settled = frame_evidence(doc["settled"], 2 * len(ROUTE) + 2, doc["top_ids"])
    # Invalid measurement must fail independently of any visual results.
    require(fresh["First"], "no fresh post-dispatch evidence")
    if doc["drained"]:
        require(not doc["InFlightThumbnailRequests"] and not doc["ActiveBitmapDecodes"] and
                all(n == 0 for n in doc["provider"]["Queue"].values()), "false drain success")
    intervals = [b["InputMs"] - a["InputMs"] for a, b in zip(steps, steps[1:])]
    return {
        "mode": doc["mode"], "steps": len(steps), "fresh": fresh, "missing": missing,
        "max_lateness_ms": round(max(step["LatenessMs"] for step in steps), 3),
        "min_actual_interval_ms": round(min(intervals), 3),
        "max_actual_interval_ms": round(max(intervals), 3),
        "stats": stats, "initial": Counter(c["State"] for c in init), "drained": doc["drained"], "drain_ms": round(doc["drain_ms"], 3),
        "settled": Counter(c["State"] for c in settled or []),
        "settled_marker_fresh": settled is not None,
        "load_failures": doc["TileLoadFailures"],
        "request_failures": doc["ThumbnailRequestsFailed"],
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("files", nargs="+", type=Path)
    args = parser.parse_args()
    out = [measure(json.loads(path.read_text(encoding="utf-8"))) for path in args.files]
    print(json.dumps(out, sort_keys=True, indent=2))


if __name__ == "__main__":
    main()
