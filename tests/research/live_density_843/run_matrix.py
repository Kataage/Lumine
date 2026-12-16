"""Run the live-density probe in fresh processes on one runner.

A/A is a baseline noise/control measurement, not a tolerance waiver. Keep
every observation; compare counterbalanced A/B and B/A without reusing app
data. The fixture may be warm in the host's OS file cache.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import time

FROZEN = "7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc"
PROTOTYPE = "fd62553c7903e372d23b0e96e7b12047b9ce6384"

# Preserve only known, path-free diagnostic assertion labels. Raw .NET
# exception text/stack may contain absolute paths.
PROBE_ASSERTIONS = {
    "A visible tile or source failed.": "tile_or_source_failure",
    "Timed out waiting for actual visible tiles.": "visible_ready_timeout",
    "Unexpected initial columns.": "initial_columns",
    "Wrong Grid 1 anchor or row count.": "grid_anchor",
    "Expected top anchor.": "top_anchor",
    "Missing wheel point.": "wheel_point",
    "Missing wheel target.": "wheel_target",
    "Routed wheel did not move one notch in the expected direction.": "wheel_notch",
    "Stale raster after wheel dispatch.": "stale_raster",
    "Unstable viewport geometry.": "unstable_geometry",
    "Wheel route did not expose a whole new row in each direction.": "row_coverage",
    "Wheel reversal did not return to the top.": "reverse_anchor",
    "Detached row.": "detached_row",
    "Missing visible geometry.": "missing_geometry",
    "Missing Skia raster.": "missing_raster",
    "Unsupported pixel format.": "pixel_format",
    "Unexpected headless DPI.": "dpi",
    "Sample outside framebuffer.": "sample_bounds",
    "Masked row lacks an ID-verified reference.": "masked_reference",
}

def probe_reason(log):
    for line in log.splitlines():
        for exception_type in ("System.InvalidOperationException: ",):
            if exception_type not in line:
                continue
            message = line.split(exception_type, 1)[1].strip()
            if message in PROBE_ASSERTIONS:
                return PROBE_ASSERTIONS[message]
            for prefix, label in (("Missing initial ID ", "initial_raster_id"),
                                  ("Ambiguous caption reference ID ", "ambiguous_caption"),
                                  ("Expected ", "row_cell_count")):
                if message.startswith(prefix) and message[len(prefix):len(prefix)+1].isdigit():
                    return label
    return "unclassified"

def validate(measurement):
    """Refuse empty interactions and impossible identity assertions."""
    seen = {1: set(), -1: set()}
    for row in measurement["steps"]:
        direction = int(row["direction"])
        expected = set(row["expected_ids"])
        if direction not in seen or len(expected) != len(row["expected_ids"]):
            raise ValueError("invalid direction or duplicate expected ID")
        seen[direction].update(expected)
        for key in ("warm_ids", "blank_ids", "wrong_ids", "unknown_ids", "settled_blank_ids", "settled_wrong_ids", "settled_unknown_ids"):
            if not set(row[key]) <= expected:
                raise ValueError(f"unexpected asset ID in {key}")
        for keys in [("blank_ids", "wrong_ids", "unknown_ids"),
                     ("settled_blank_ids", "settled_wrong_ids", "settled_unknown_ids")]:
            classes = [set(row[key]) for key in keys]
            if len(set().union(*classes)) != sum(map(len, classes)):
                raise ValueError("overlapping raster classifications")
    columns = int(measurement["columns"])
    if columns <= 0 or any(len(ids) < columns for ids in seen.values()):
        raise ValueError("at least one full newly visible row per direction required")

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for x in ("baseline", "candidate", "fixture", "output", "args"):
        parser.add_argument("--" + x, type=Path, required=True)
    parser.add_argument("--offline", action="store_true", help="allow non-Windows harness validation")
    opts = parser.parse_args()
    assert os.name == "nt" or opts.offline, "Windows runner required"
    out = opts.output.resolve()
    assert not out.exists(), "output must be new"
    out.mkdir(parents=True)
    report = dict(protocol=1, runs=[], release_qualified=False, os_cache_flushed=False,
                  host=os.environ.get("ImageVersion", os.name),
                  input_revision={"A": FROZEN, "B": PROTOTYPE})
    evidence = out / "evidence"
    evidence.mkdir()
    config = json.loads(opts.args.read_text(encoding="utf-8"))
    roots = {x: getattr(opts, y).resolve() for x, y in [("A","baseline"),("B","candidate")]}
    assemblies = {k:hashlib.sha256((p.parent / "Lumine.Viewer.dll").read_bytes()).hexdigest() for k,p in roots.items()}
    report["viewer_assemblies"] = assemblies
    assert assemblies["A"] != assemblies["B"], "same Viewer assembly in both arms"
    order = ["AA", "AB", "BA"]
    # Each scenario is paired under the same runner load, not all A followed by all B.
    ordinal = 0
    for trial, pair in enumerate(order):
        for scenario in config["scenarios"] if trial % 2 == 0 else reversed(config["scenarios"]):
            for slot, arm in enumerate(pair):
                ordinal += 1
                case = out / f"{ordinal:03d}"
                case.mkdir()
                output = case / "probe.json"
                data = case / "scratch"
                data.mkdir()
                replacements = dict(fixture=str(opts.fixture.resolve()), output=str(output), scratch=str(data))
                cli = [arg.format(**replacements) for arg in scenario["args"]]
                command = ["dotnet", str(roots[arm]), *cli]
                start = time.monotonic()
                error = None
                try:
                    with (case / "process.log").open("wb") as stream:
                        result = subprocess.run(command, cwd=case, stdout=stream,
                                                stderr=subprocess.STDOUT, timeout=32)
                    if result.returncode:
                        reason = probe_reason((case / "process.log").read_text(encoding="utf-8", errors="replace"))
                        error = f"probe_exit_{result.returncode}:{reason}"
                    value = json.loads(output.read_text(encoding="utf-8-sig")) if output.is_file() else None
                    if not isinstance(value, dict):
                        error = error or "missing_report"
                    elif not error:
                        try:
                            validate(value)
                        except (ValueError, KeyError, TypeError) as exc:
                            error = f"invalid_contract:{type(exc).__name__}"
                except (OSError, ValueError, subprocess.TimeoutExpired) as exc:
                    error, value = type(exc).__name__, None
                report["runs"].append(dict(pair=pair, position=slot, arm=arm, scenario=scenario["name"],
                                           elapsed_ms=round((time.monotonic()-start)*1000,1),
                                           error=error, measurement=value))
                (evidence / "summary.json").write_text(json.dumps(report, indent=2, allow_nan=False), encoding="utf-8")
                print(ordinal, pair, arm, scenario["name"], error or "measured", flush=True)
    assert ordinal > 0, "no configured interactions"
    check = subprocess.run(["dotnet", str(roots["A"]), "--live-density-verify-only", "1",
                            "--live-density-root", str(opts.fixture.resolve())], timeout=45)
    report["fixture_integrity_after_all_runs"] = check.returncode == 0
    (evidence / "summary.json").write_text(json.dumps(report, indent=2, allow_nan=False), encoding="utf-8")
    return int(check.returncode != 0 or any(r["error"] for r in report["runs"]))

if __name__ == "__main__":
    raise SystemExit(main())
