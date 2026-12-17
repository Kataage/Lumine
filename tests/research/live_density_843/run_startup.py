"""Run startup idle controls without reusing app state or risking pathful logs."""
import argparse
import json
from pathlib import Path
import subprocess
import tempfile

# Keep stage IDs, never raw .NET messages, paths, or stack traces.
FAILURES = {
    "Startup geometry must be Grid 1": "startup_geometry",
    "Startup changed the set of visible IDs.": "startup_geometry_shift",
    "Gesture or viewport shift before startup idle sample.": "unexpected_startup_input",
    "unexpected active source or decoder after 10 s idle without a gesture": "startup_idle_drain",
    "Startup did not reach an ID-correct visible raster.": "startup_raster",
    "First real wheel notch did not move Grid 1": "wheel_notch",
    "First gesture did not expose the exact next full row.": "adjacent_geometry",
    "Stale post-input raster.": "stale_raster",
    "First-gesture viewport failed to settle within 10 s.": "wheel_settle",
    "Unexpected active source or decoder after the 10 s post-wheel idle gate.": "wheel_idle_drain",
    "Expected pinned field ": "probe_shape",
    "A purported warm bitmap lacked exact pre-input residency": "ambiguous_cache_boundary",
}

def failure_stage(stderr):
    for line in stderr.decode("utf-8", errors="replace").splitlines():
        prefix = "System.InvalidOperationException: "
        if prefix in line:
            msg = line.split(prefix, 1)[1].casefold()
            for assertion, label in FAILURES.items():
                if msg.startswith(assertion.casefold()):
                    return label
    return "unclassified"

def main():
    p = argparse.ArgumentParser()
    for arg in ("dll", "fixture", "evidence"):
        p.add_argument("--"+arg, type=Path, required=True)
    p.add_argument("--repeats", type=int, default=3, choices=(1, 2, 3))
    a = p.parse_args()
    dll, fixture, out = (a.dll.resolve(), a.fixture.resolve(), a.evidence.resolve())
    out.mkdir(parents=True, exist_ok=False)
    reports = []
    failed = False
    for trial in range(a.repeats):
        modes = ("default", "disabled") if trial % 2 == 0 else ("disabled", "default")
        for mode in modes:
            status = "missing_report"
            with tempfile.TemporaryDirectory(prefix="lumine-idle-") as wd:
                measurement = Path(wd) / "probe.json"
                try:
                    rv = subprocess.run(
                        ["dotnet", str(dll), "--startup-idle-root", str(fixture),
                         "--startup-idle-prefetch", mode, "--output", str(measurement)],
                        stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, cwd=wd, timeout=38)
                    if rv.returncode:
                        status = f"probe_exit_{rv.returncode}:{failure_stage(rv.stderr)}"
                    elif measurement.is_file():
                        payload = json.loads(measurement.read_text(encoding="utf-8-sig"))
                        if not isinstance(payload, dict):
                            raise ValueError("expected object")
                        (out / f"idle-{trial}-{mode}.json").write_text(
                            json.dumps(payload, indent=2, allow_nan=False), encoding="utf-8")
                        status = "measured"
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
        "qualification": False, "os_cache_flushed": False,
        "records": reports, "fixture_integrity": check.returncode == 0,
    }, indent=2), encoding="utf-8")
    return int(failed or check.returncode != 0)

if __name__ == "__main__":
    raise SystemExit(main())
