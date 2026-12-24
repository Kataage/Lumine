"""Pinned #805 diagnostic. Upload only the generated evidence/*.json."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time
import zipfile

BASE = "7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc"
CANON = "0df0faeae85177cf865e2f35b6ccc1d8a1d45e85"
RESEARCH = Path("tests/research/live_density_843")
BENCH = Path("tools/Lumine.Viewer.Benchmarks")
SMOKE = Path("tests/Lumine.Viewer.Smoke")
BUILD = Path("bin/Release/net10.0")
ARMS = ("plain", "stage", "draw")
TRIALS = 6
DRAW_FILES = {
    "cold-draw-harness.patch": "31313ab76ef88272efa1e24a2fde9ba4a2ad32754e9107d03dff8e857c4e0a33",
    "reduce_cold_draw.py": "58b41c03b19258230ec273cdb858219ca07f896914626022d6460cf52d4f1e38",
    "viewer-exact-draw-controls.patch": "43833f472f53a4bc869a0abc206834977ee1cabb5791c20c3391366c3f94ad05",
    "viewer-exact-draw.patch": "c4c4addd30dfff60e2e17abf2f8f1795233ce461992a8e2f1ba0fbf3726e489a",
}
# Allow only the known enum/state labels in measurements. Assertions and
# exception text may contain paths and must never enter exported JSON.
LABELS = {
    "blank", "correct", "unknown", "wrong", "fixed", "immediate", BASE,
    "ForegroundAttemptStarted", "ForegroundThumbnailReady", "BackgroundLeaseAcquired",
    "ForegroundLeaseAcquired", "ReusedLeaseAcquired", "WarmDescriptorPublished",
    "ImageSourceAssigned", "Cancelled", "Superseded", "Faulted",
}


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def git(repo, *args):
    return subprocess.check_output(["git", *map(str, args)], cwd=repo, timeout=30,
                                   encoding="utf-8").strip()


def identity(repo, expected=None):
    head = git(repo, "rev-parse", "HEAD")
    require(expected is None or head == expected, "wrong revision")
    require(not git(repo, "status", "--porcelain", "--untracked-files=normal"), "dirty input")
    return head


def write(path, data):
    temp = path.with_suffix(".tmp")
    temp.write_text(json.dumps(data, allow_nan=False, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    temp.replace(path)


def numeric_record(value):
    if isinstance(value, dict):
        return all(re.fullmatch(r"[A-Za-z_][A-Za-z_0-9]*", key) is not None and numeric_record(v)
                   for key, v in value.items())
    if isinstance(value, list):
        return all(numeric_record(v) for v in value)
    if isinstance(value, str):
        return value in LABELS
    if isinstance(value, float):
        return math.isfinite(value)
    return value is None or isinstance(value, int)


def run(cwd, *args, timeout, env=None, capture=False):
    return subprocess.run(list(map(str, args)), cwd=cwd, env=env, timeout=timeout,
                          stdout=subprocess.PIPE if capture else None,
                          stderr=subprocess.STDOUT if capture else None)


def source(canonical, handoff, archive, dst, arm):
    with zipfile.ZipFile(archive) as z:
        z.extractall(dst)  # local git archive of the exact frozen commit
    for name in ("BurstDensityProbe.cs", "FrozenBurstResidency.cs", "HeavyProvider.cs",
                 "LiveDensityProbe.cs", "Program.cs"):
        shutil.copyfile(canonical / "overlay" / name, dst / BENCH / name)
    patches = [canonical / "cold-wave-harness.patch"]
    if arm != "plain":
        patches += [canonical / "cold-attempt-trace.patch"]
    if arm == "stage":
        patches += [canonical / "cold-attempt-barriers.patch"]
    if arm == "draw":
        patches += [handoff / name for name in ("viewer-exact-draw.patch", "cold-draw-harness.patch",
                                               "viewer-exact-draw-controls.patch")]
    # The Draw and lease-barrier smoke patches independently modify the same
    # entry point, so these controls must use separate archived trees.
    for patch in patches:
        for args in (("git", "apply", "--check", patch), ("git", "apply", patch)):
            run(dst, *args, timeout=15).check_returncode()


def plain_evidence(doc, targets):
    require(doc["mode"] == "fixed" and doc["start_condition"] == "immediate"
            and doc["pre_burst"]["PollCount"] == 1, "noncanonical arm")
    require(doc["drained"] is True and doc["ThumbnailRequestsFailed"] == doc["TileLoadFailures"] == 0,
            "idle or tile failure")
    require(type(doc["TickFrequency"]) is int and doc["TickFrequency"] > 0, "invalid clock")
    seen, rows = set(), []
    for s in doc["steps"]:
        for name in ("Raw", "First", "Later"):
            f = s[name]
            if f is not None:
                require(s["InputTicks"] <= f["RenderStartTicks"] <= f["BeforeReadTicks"] <= f["AfterReadTicks"],
                        "expected monotonic raster clock")
        ids = targets.intersection(s["NeverVisibleIds"])
        require(not (seen & ids) and (not ids or s["Direction"] == 1), "misattributed first exposure")
        seen |= ids
        for asset in sorted(ids):
            row = {"id": asset, "generation": s["Generation"]}
            for name in ("First", "Later"):
                frame = s[name]
                if frame is None:
                    row[name] = "deadline_skipped"
                elif frame["ObservedToken"] != frame["ExpectedToken"]:
                    row[name] = "stale"
                else:
                    cells = [c for c in frame["Cells"] if c["ExpectedId"] == asset]
                    require(len(cells) == 1, "missing exact cell")
                    row[name] = cells[0]["State"]
            rows.append(row)
    require(seen == targets, "missing exact first exposure")
    return rows


def validate(doc, arm, measure, cold, draw, targets):
    require(doc["exact_tile_trace"] is None, "legacy trace unexpectedly enabled")
    require((doc["exact_cold_attempts"] is not None) == (arm != "plain"), "wrong attempt arm")
    require((doc.get("exact_cold_draws") is not None) == (arm == "draw"), "wrong draw arm")
    summary = {"raster": measure(doc), "exact_first_exposures": plain_evidence(doc, targets)}
    if arm == "stage":
        summary["exact_stage"] = cold(doc)
    elif arm == "draw":
        summary["exact_draw"] = draw(doc)
    return summary


def main():
    p = argparse.ArgumentParser(description=__doc__)
    for flag in ("harness", "canonical", "frozen", "scratch"):
        p.add_argument("--" + flag, required=True, type=Path)
    a = p.parse_args()
    scratch = a.scratch.resolve()
    scratch.mkdir()
    evidence = scratch / "evidence"
    evidence.mkdir()
    archive, fixture = scratch / "frozen.zip", scratch / "fixture"
    raw = scratch / "raw"
    raw.mkdir()
    deadline = time.monotonic() + 20*60
    report = dict(baseline=BASE, canonical=CANON, instrumentation_order=ARMS, planned_repeats=TRIALS,
                  build="headless Windows Skia", release_qualified=False, os_cache_flushed=False,
                  observer_perturbation_possible=True, fixture_integrity=None, failed=False,
                  steps={}, records=[dict(arm=arm, trial=n, status="not_run")
                                     for arm in ARMS for n in range(1, TRIALS+1)])

    def save():
        write(evidence / "manifest.json", report)

    def phase(key, fn):
        print(f"--- {key}", flush=True)
        try:
            require(time.monotonic() < deadline, "runner time budget expired")
            fn()
        except (ValueError, OSError, subprocess.SubprocessError) as exc:
            print(f"FAILED {key}: {exc}", file=sys.stderr, flush=True)
            report["steps"][key] = type(exc).__name__
            report["failed"] = True
            return False
        else:
            report["steps"][key] = "validated"
            return True
        finally:
            save()

    def remaining(seconds):
        now = deadline-time.monotonic()
        require(now > 0, "runner time budget expired")
        return min(seconds, now)

    frozen, canon, harness = [path.resolve() for path in (a.frozen, a.canonical, a.harness)]
    h, c = harness / RESEARCH, canon / RESEARCH

    def setup():
        require(os.name == "nt" and sys.version_info >= (3, 11), "requires Windows and Python 3.11+")
        require(not any(scratch.is_relative_to(root) for root in (frozen, canon, harness)),
                "scratch must be outside all checkouts")
        identity(frozen, BASE)
        identity(canon, CANON)
        report["harness_revision"] = identity(harness)
        require(shutil.disk_usage(scratch).free >= 7*2**30, "requires 7 GiB free scratch")
        for name, digest in DRAW_FILES.items():
            require(hashlib.sha256((h / name).read_bytes()).hexdigest() == digest, "handoff changed")
        report["draw_input_sha256"] = DRAW_FILES
        report["runner_image"] = os.environ.get("ImageVersion", "unknown")
        git(frozen, "archive", "--format=zip", f"--output={archive}", BASE)

    save()
    if not phase("inputs", setup):
        return 1

    sys.path[:0] = [str(c), str(h)]
    from reduce_cold_wave import collect as cold, TARGETS
    from reduce_cold_draw import collect as draw
    from run_residency import failure_stage
    from summarize_burst import measure

    base_env = {k: v for k, v in os.environ.items()
                if k not in {"LUMINE_EXACT_ATTEMPT_BARRIERS", "LUMINE_EXACT_DRAW_CONTROLS",
                             "LUMINE_EXACT_TILE_TRACE"}}
    prepared = False
    verifier = None
    for arm in ARMS:
        tree = scratch / arm
        dll = tree / BENCH / BUILD / "Lumine.Viewer.Benchmarks.dll"

        def build():
            source(c, h, archive, tree, arm)
            run(tree, "dotnet", "--version", timeout=remaining(15)).check_returncode()
            run(tree, "dotnet", "build", BENCH / "Lumine.Viewer.Benchmarks.csproj",
                "-c", "Release", "-v", "minimal", timeout=remaining(150)).check_returncode()

        if not phase(arm + ":build", build):
            continue
        if not prepared:
            # A failed/partial generation must not become a different cohort.
            if arm != "plain":
                continue
            prepared = phase("fixture:prepare", lambda: run(
                tree, "dotnet", dll, "--live-density-root", fixture, "--live-density-prepare-only", 1,
                timeout=remaining(120), env=base_env).check_returncode())
            if not prepared:
                continue
            verifier = (tree, dll)
        if arm != "plain":
            def controls():
                project = SMOKE / "Lumine.Viewer.Smoke.csproj"
                run(tree, "dotnet", "build", project, "-c", "Release", "-v", "minimal",
                    timeout=remaining(100)).check_returncode()
                flag = "LUMINE_EXACT_ATTEMPT_BARRIERS" if arm == "stage" else "LUMINE_EXACT_DRAW_CONTROLS"
                proc = run(tree, "dotnet", SMOKE / BUILD / "Lumine.Viewer.Smoke.dll",
                           env=base_env | {flag: "1"}, timeout=remaining(45), capture=True)
                log = proc.stdout.decode("utf-8", errors="replace")
                print(log, flush=True)
                proc.check_returncode()
                checks = ("attempt-barrier released: id=25;", "attempt-barrier superseded: id=25;") if arm == "stage" else (
                    "attempt-draw controls: no-call=0; pass-through=1; stale=1; raster_equal=True;",)
                require(all(line in log for line in checks), "expected independent positive controls missing")

            if not phase(arm + ":controls", controls):
                continue

        for entry in report["records"]:
            if entry["arm"] != arm:
                continue
            stem = f"{arm}-{entry['trial']:02d}"
            dest = raw / f"{stem}.json"
            args = ["--burst-density-root", fixture, "--burst-density-mode", "fixed",
                    "--burst-density-start", "immediate", "--burst-density-cold-stage", int(arm != "plain"),
                    "--burst-density-trace", 0, "--output", dest]
            if arm == "draw":
                args += ["--burst-density-draw-trace", 1]
            entry["status"] = "running"
            save()
            print(stem, flush=True)
            try:
                proc = run(tree, "dotnet", dll, *args, env=base_env,
                           timeout=remaining(45), capture=True)
                entry["exit_code"] = proc.returncode
                if proc.returncode:
                    entry["failure_stage"] = failure_stage(proc.stdout)
                    print(proc.stdout.decode("utf-8", errors="replace"), file=sys.stderr, flush=True)
                if dest.is_file():
                    entry["bytes"] = dest.stat().st_size
                    entry["sha256"] = hashlib.sha256(dest.read_bytes()).hexdigest()
                    doc = json.loads(dest.read_text(encoding="utf-8-sig"))
                    require(isinstance(doc, dict) and numeric_record(doc), "non-numeric raw payload")
                    write(evidence / f"{stem}.json", doc)
                    summary = validate(doc, arm, measure, cold, draw, TARGETS)
                    write(evidence / f"{stem}-reduced.json", summary)
                require(proc.returncode == 0 and dest.is_file(), "probe failed or missing raw evidence")
            except (ValueError, KeyError, TypeError, OSError, subprocess.SubprocessError) as exc:
                print(f"FAILED {stem}: {exc}", file=sys.stderr, flush=True)
                entry["status"] = type(exc).__name__
                report["failed"] = True
            else:
                entry["status"] = "validated"
            finally:
                save()

    if verifier is not None:
        tree, dll = verifier
        report["fixture_integrity"] = phase("fixture:verify", lambda: run(
            tree, "dotnet", dll, "--live-density-root", fixture, "--live-density-verify-only", 1,
            timeout=remaining(100), env=base_env).check_returncode())
    report["failed"] |= report["fixture_integrity"] is not True or any(
        item["status"] != "validated" for item in report["records"])
    save()
    return int(report["failed"])


if __name__ == "__main__":
    sys.exit(main())
