"""Compare the same fixed route under immediate and exact-residency startup conditions without reusing app state or risking pathful logs."""
import argparse
import json
from pathlib import Path
import subprocess
import tempfile

def failure_stage(stderr):
    # .NET stack text can include absolute paths; only retain known stage codes.
    patterns = {
        "Initial ready viewport timed out.": "startup_ready_timeout",
        "Initial marker or source-ID raster control": "startup_raster",
        "Unexpected initial density.": "startup_density",
        "Wrong virtual row geometry.": "row_geometry",
        "Wrong virtual row pitch.": "row_pitch",
        "Wheel notch ": "wheel_geometry",
        "Burst did not expose meaningful new image IDs": "route_coverage",
        "Burst did not return to its anchor.": "burst_anchor",
        "Sampling point is clipped.": "sample_clipped",
    }
    for line in stderr.decode("utf-8", errors="replace").splitlines():
        prefix = "System.InvalidOperationException: "
        if prefix in line:
            msg = line.split(prefix, 1)[1]
            for assertion, label in patterns.items():
                if msg.startswith(assertion):
                    return label
    return "unclassified"

def main():
    p = argparse.ArgumentParser()
    for arg in ("dll", "fixture", "evidence"):
        p.add_argument("--"+arg, type=Path, required=True)
    p.add_argument("--repeats", type=int, default=3, choices=(1, 2, 3))
    p.add_argument("--instrumentation", choices=("plain", "trace"), default="plain")
    a = p.parse_args()
    dll, fixture, out = (a.dll.resolve(), a.fixture.resolve(), a.evidence.resolve())
    out.mkdir(parents=True, exist_ok=False)
    reports = []
    failed = False
    for trial in range(a.repeats):
        modes = ("immediate", "resident") if trial % 2 == 0 else ("resident", "immediate")
        for mode in modes:
            status = "missing_report"
            with tempfile.TemporaryDirectory(prefix="lumine-residency-") as wd:
                measurement = Path(wd) / "probe.json"
                try:
                    rv = subprocess.run(
                        ["dotnet", str(dll), "--burst-density-root", str(fixture),
                         "--burst-density-mode", "fixed", "--burst-density-start", mode, "--burst-density-trace", "1" if a.instrumentation == "trace" else "0", "--output", str(measurement)],
                        stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, cwd=wd, timeout=38)
                    if rv.returncode:
                        status = f"probe_exit_{rv.returncode}:{failure_stage(rv.stderr)}"
                    elif measurement.is_file():
                        payload = json.loads(measurement.read_text(encoding="utf-8-sig"))
                        if not isinstance(payload, dict):
                            raise ValueError("expected object")
                        (out / f"resident-{trial}-{mode}.json").write_text(
                            json.dumps(payload, indent=2, allow_nan=False), encoding="utf-8")
                        status = "measured"
                        if payload.get("geometry_verified") is not True:
                            status = "geometry_unverified"
                        elif payload.get("drained") is not True:
                            status = "idle_drain_failed"
                        elif (payload.get("mode") != "fixed"
                              or payload.get("start_condition") != mode
                              or (payload.get("pre_burst") or {}).get("TargetIds") != list(range(31, 37))
                              or (payload.get("pre_burst") or {}).get("AnchorIntersectingIds") != []):
                            status = "invalid_treatment_geometry"
                        elif ((payload.get("exact_tile_trace") is not None) != (a.instrumentation == "trace")
                              or (payload.get("exact_tile_trace") or {}).get("Dropped", 0) != 0):
                            status = "invalid_trace_witness"
                        elif mode == "resident" and payload["pre_burst"].get("ResidentConditionMet") is not True:
                            status = "inconclusive_residency"
                except (subprocess.TimeoutExpired, OSError, ValueError) as e:
                    status = type(e).__name__
            failed |= status != "measured"
            reports.append({"trial": trial, "mode": mode, "status": status})
            print(trial, mode, status, flush=True)
    check = subprocess.run(
        ["dotnet", str(dll), "--live-density-verify-only", "1", "--live-density-root", str(fixture)],
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=45)
    (out / "manifest.json").write_text(json.dumps({
        "baseline": "7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc",
        "instrumentation": a.instrumentation, "qualification": False, "os_cache_flushed": False,
        "records": reports, "fixture_integrity": check.returncode == 0,
    }, indent=2), encoding="utf-8")
    return int(failed or check.returncode != 0)

if __name__ == "__main__":
    raise SystemExit(main())
