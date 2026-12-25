"""#844: isolated same-runner diagnostic, NOT owner/release qualification.

Two distinct fresh Git checkouts, Python >=3.11 stdlib, Windows x64 VS + .NET
from global.json. Output MUST be a new directory outside both trees. Upload
only evidence/*.json even on failure, never logs, DBs, PNGs or binaries.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import random
import re
import shutil
import struct
import subprocess
import sys
import zlib

BASE = "7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc"
TARGETS = [0, 250, 500, 750, 999, 500, 0]
SIZE = 2400, 2800
EXPECTED = {
    "noise": "76ca9e0414e4e77e1c49c510d68713eafabe5ebd3dee1b50be961480b973764e",
    "flat": "349eb09cbe178c391576e3d9616476c8988184ca5980b5cc4f8de066a664a9aa"
}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def chunk(kind, body):
    return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))


def templates():
    # Exact decoded fixture20 pixels (including the two edge rows of the
    # resized linear gradient). Use unfiltered PNG rows for dependency-free
    # repeatability; encoder bytes may differ from Pillow, not raw pixels.
    w, h = SIZE
    gradient = bytearray((2*y + 1)*256//(2*h) for y in range(h))
    gradient[11], gradient[-12] = 0, 255
    flat = b"".join(bytes([x]) * (w*3) for x in gradient)
    noise = random.Random(782351).randbytes(w*h*3)
    require(sha(flat) == EXPECTED["flat"] and sha(noise) == EXPECTED["noise"], "fixture RGB")
    header = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0))
    for name, rgb, level in (("flat", flat, 6), ("flat_store", flat, 0), ("noise", noise, 6)):
        rows = b"".join(b"\x00" + rgb[i:i+w*3] for i in range(0, len(rgb), w*3))
        data = zlib.compress(rows, level)
        require(zlib.decompress(data) == rows, "invalid deflate")
        require(len(data) < 100_000 if name == "flat" else 20_000_000 < len(data) < 21_000_000,
                "fixture byte range")
        yield name, header + chunk(b"IDAT", data)


def kind(i):
    # ModifiedNewest order. Heavy clusters at all five actual seek positions,
    # compressed control between them. No hardlinks or assumed OS-cache flush.
    heavy = i < 32 or i >= 968 or any(-8 <= i-x < 24 for x in (250, 500, 750))
    return ("noise" if (i + i//250) % 2 else "flat_store") if heavy else "flat"


def make_library(folder):
    source = dict(templates())
    folder.mkdir()
    counts = dict.fromkeys(source, 0)
    sizes = {}
    digest = hashlib.sha256()
    for i in range(1000):
        tag = kind(i)
        counts[tag] += 1
        path = folder / f"generated-{i:04d}.png"
        # Unique files/identities, same decoded controls. No generation metadata.
        suffix = chunk(b"tEXt", f"ID\x00{i:04d}".encode("ascii")) + chunk(b"IEND", b"")
        with path.open("xb") as f:
            f.write(source[tag])
            f.write(suffix)
        stamp = 1700000000 - i
        os.utime(path, (stamp, stamp))
        sizes[tag] = len(source[tag]) + len(suffix)
        digest.update(hashlib.sha256(source[tag] + suffix).digest())
    require(counts["flat"] == 840, "fixture size")
    return dict(counts=counts, png_bytes=sizes, rgb_sha256=EXPECTED, dimensions=SIZE,
                aggregate_sha256=digest.hexdigest(), target_kinds=[kind(i) for i in TARGETS],
                zlib=zlib.ZLIB_RUNTIME_VERSION)


def verify_library(folder, manifest):
    digest = hashlib.sha256()
    files = sorted(folder.iterdir())
    require(len(files) == 1000, "source count changed")
    for i, p in enumerate(files):
        require(p.name == f"generated-{i:04d}.png" and p.stat().st_mtime == 1700000000-i,
                "generated source changed")
        with p.open("rb") as f:
            digest.update(hashlib.file_digest(f, "sha256").digest())
    require(digest.hexdigest() == manifest["aggregate_sha256"], "original bytes changed")


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def numeric(s):
    return re.fullmatch(r"-?\d+(?:\.\d+)?", str(s)) is not None


def metrics(path):
    report = read(path)
    values = {}
    for m in report["measurements"]:
        values.setdefault(m["name"], []).append(m["durationMs"])
    keep = {k: v for k, v in report["metadata"].items() if numeric(v)}
    return dict(ms=values, counters=keep)


def target_rows(log):
    rows = []
    for line in log.read_text(encoding="utf-8-sig").splitlines():
        if "[scroll-diagnostics] target=" in line:
            fields = line.split("[scroll-diagnostics] ", 1)[1].split(",")
            row = {}
            for field in fields:
                k, v = field.split("=", 1)
                if re.fullmatch(r"[a-z_]+", k) and (numeric(v) or v in ("True", "False", "png", "unavailable")):
                    row[k] = v
            rows.append(row)
    return rows


def product_report(directory, rev, evidence):
    for mode in ("cold", "warm"):
        path = directory / f"{mode}.json"
        if path.is_file():
            data = metrics(path)
            info = read(path)["metadata"]
            data["bootstrap"] = info.get("filesystem.bootstrap_mode")
            evidence[mode] = data
    log = directory / "data/logs/runtime.log"
    if log.is_file():
        evidence["targets"] = target_rows(log)
    summary = read(directory / "summary.json")
    require(summary["automatedDecision"] == summary["productAutomated"]["result"] == "pass"
            and summary["appRevision"] == rev and summary["assetCount"] == 1000
            and summary["thumbnailStorageMode"] == "MemoryOnly"
            and summary["acceptanceCriteria"] == dict(minimumAssets=1000, browseSecondsPerRun=60,
                                                       idleSecondsPerRun=10, maxFastScrollMs=1500),
            "wrapper contract")
    rows = evidence["targets"]
    require([int(r["target"]) for r in rows] == TARGETS * 2, "target diagnostics")
    for offset, mode in enumerate(("cold", "warm")):
        r = evidence[mode]
        require(len(r["ms"]["viewer.fast_scroll_refresh"]) == 7, "incomplete fast-scroll")
        for k in ("viewer.active_bitmap_decodes", "viewer.in_flight_thumbnail_requests",
                  "thumbnail.active_workers", "thumbnail.queue_interactive",
                  "thumbnail.queue_background", "thumbnail.queue_foreground"):
            require(int(r["counters"][k]) == 0, "post-idle busy")
        # Confirm real heavy sources were exercised, not just created.
        seen = rows[offset*7:offset*7+7]
        require(any(float(t.get("source_mib", 0)) > 19 and t.get("source_format") == "png"
                    for t in seen), "no heavy target confirmed")


def raster(directory, case, evidence):
    result = directory / "diagnostic.json"
    evidence[case] = metrics(result)
    m = read(result)["metadata"]
    require(0 <= int(m["thumbnail_requests"]) <= 1600 and
            0 <= int(m["max_decoded_bitmap_bytes"]) <= 33554432, "raster budgets")
    if case == "direct":
        b, d, o = (int(m["skia_frame_" + s + "_samples"]) for s in
                   ("blue_thumbnail", "dark_placeholder", "other"))
        require(int(m["skia_frame_audit_columns"]) == int(m["columns"]) == 7
                and int(m["skia_frame_sample_y"]) == 710 and b > 0 and d >= 0
                and b+d == 7 and o == 0, "direct raster")
        images = ["frame"]
    elif case == "routed":
        require(m["small_scroll_input_kind"] == "direct-scrollviewer-offset"
                and m["wheel_probe_input_kind"] == "routed-headless-mouse-wheel"
                and int(m["wheel_probe_routed_event_count"]) >= 4
                and int(m["wheel_request_checkpoint_before_input"]) <=
                int(m["wheel_request_checkpoint_after_input"]) <= int(m["thumbnail_requests"])
                and int(m["wheel_request_checkpoint_fast_seek"]) >= int(m["wheel_request_checkpoint_cold_small"])
                and 0 < float(m["wheel_probe_first_offset_px"]) < float(m["wheel_probe_fourth_offset_px"]),
                "wheel input provenance")
        for s in ("first", "fourth"):
            require(int(m["wheel_probe_scroll_intent_after_" + s]) == 1 and
                    int(m[f"wheel_probe_{s}_blue"]) + int(m[f"wheel_probe_{s}_dark"]) == 7, "routed raster")
        images = ["first-wheel", "fourth-wheel"]
    elif case == "raw":
        require(m["raw_wheel_probe_input_kind"] == "routed-pointerwheel-no-auto-flush"
                and int(m["raw_wheel_routed_event_count"]) == int(m["raw_wheel_direction_after"]) == 1
                and float(m["raw_wheel_offset_delta_px"]) > 0
                and all(m["raw_wheel_"+s] == "True" for s in
                        ("pre_witness_valid", "post_dispatch_witness_changed", "post_dispatch_frame_changed"))
                and int(m["raw_wheel_post_dispatch_changed_viewer_samples"]) >= 64
                and 1 <= int(m["raw_wheel_post_dispatch_passes"]) <= 3, "raw input provenance")
        for s in ("first_tick", "post_dispatch", "post_flush"):
            require(int(m[f"raw_wheel_{s}_blue"])+int(m[f"raw_wheel_{s}_dark"]) == 7, "raw raster")
        images = ["raw-before-input", "raw-first-explicit-tick", "raw-first-post-dispatch-render",
                  "raw-after-headless-flush"]
    else:
        layout, density = case.split("-")
        require(m["wheel_sequence_input_kind"] == "routed-pointerwheel-first-raster"
                and m["wheel_sequence_layout"] == layout and m["wheel_sequence_density"] == density
                and (layout != "list" or int(m["wheel_sequence_columns"]) == 1)
                and [int(m["wheel_sequence_" + s]) for s in ("steps", "forward_steps", "reverse_steps",
                         "direction_changes")] == [10, 6, 4, 2]
                and int(m["wheel_sequence_changed_samples_min"]) >= 64
                and 1 <= int(m["wheel_sequence_dispatch_passes_max"]) <= 3, "reversal raster")
        maximum = int(m["wheel_sequence_rendered_unready_max"])
        if case in ("grid-0", "grid-2"):
            # Extra fixed-density probes, NOT part of the existing Grid 1 / List 1 gate.
            # Keep detected misses visible regardless of the gate disposition.
            require(maximum >= 0, "invalid first-raster count")
            evidence[case]["exploratory_first_raster_misses"] = maximum > 0
            print(f"EXPLORATORY {case}: first-raster unready peak = {maximum}", flush=True)
        else:
            require(maximum == 0, "reversal first-raster unready")
        images = ["sequence-before", "sequence-10-forward"]
    for name in images:
        require((directory / (name + ".png")).stat().st_size > 0, "empty frame")


def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root, encoding="utf-8").strip()


def frozen_inputs(root):
    require(not git(root, "status", "--porcelain", "--untracked-files=normal"), "dirty checkout")
    files = git(root, "ls-files", "--", "src", "build", "Directory.*", "global.json", "Lumine.sln",
                ".github/workflows/v2-foundation.yml", "tools/Lumine.Viewer.Benchmarks",
                "tests/Lumine.Viewer.Smoke").splitlines()
    return {f: sha((root / f).read_bytes()) for f in files}


def run(root, env, *cmd, capture=False):
    # CI job timeout is the outer watchdog, not a longer acceptance window.
    proc = subprocess.run([str(p) for p in cmd], cwd=root, env=env, stdout=subprocess.PIPE if capture else None,
                          stderr=subprocess.STDOUT if capture else None)
    if not capture:
        proc.check_returncode()
    return proc


def run_probe(root, env, probe, evidence):
    p = run(root, env, "dotnet", "tests/Lumine.Viewer.Smoke/bin/Release/net10.0/Lumine.Viewer.Smoke.dll",
            *probe.split(), capture=True)
    lines = p.stdout.decode("utf-8", errors="replace").splitlines()
    evidence[probe] = [dict(re.findall(r"([A-Za-z-]+)=(\d+|True|False)\b", line)) for line in lines
                       if line.startswith(("gated ", "after ", "rearms=", "elapsed=", "warm-bitmap-on-move="))]
    print(probe, evidence[probe], flush=True)
    p.check_returncode()
    require(evidence[probe] and evidence[probe][0].get("hold") == probe.split()[0], "probe did not run")
    if probe.endswith("idle-stall"):
        require(any(r.get("pending") == "0" and r.get("rearmed") == "1" for r in evidence[probe])
                and any(r.get("warm-bitmap-on-move") == "25" for r in evidence[probe]), "missing exact reuse")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ("baseline", "candidate", "output"):
        parser.add_argument("--" + key, type=Path, required=True)
    args = parser.parse_args()
    require(os.name == "nt" and sys.version_info >= (3, 11), "requires Windows and Python 3.11+")
    roots = {"baseline": args.baseline.resolve(), "candidate": args.candidate.resolve()}
    out = args.output.resolve()
    require(not out.exists() and not any(out.is_relative_to(p) for p in roots.values()),
            "new output outside each checkout required")
    revisions = {k: git(p, "rev-parse", "HEAD") for k, p in roots.items()}
    require(revisions["baseline"] == BASE and revisions["candidate"] != BASE, "unexpected revisions")
    before, after = (frozen_inputs(p) for p in roots.values())
    delta = {f for f in before.keys() | after.keys() if before.get(f) != after.get(f)}
    require(delta == {"src/Lumine.Viewer/ThumbnailViewerControl.cs",
                      "src/Lumine.Viewer/DecodedBitmapCache.cs",
                      "tests/Lumine.Viewer.Smoke/Program.cs"}, "unexpected product or gate differences")
    out.mkdir(parents=True)
    evidence = out / "evidence"
    evidence.mkdir()
    library = out / "fixture"
    result = dict(revisions=revisions, order=list(roots), run="hosted synthetic only; OS cache not flushed",
                  windows=os.environ.get("ImageVersion", "unknown"), cpus=os.cpu_count(),
                  python=sys.version.split()[0], failed=[], complete=[], arms={},
                  release_qualified=False, exploratory_density_findings=[])
    status = evidence / "summary.json"

    def save():
        status.write_text(json.dumps(result, indent=2, allow_nan=False), encoding="utf-8")

    def step(label, action):
        print(f"--- {label}", flush=True)
        try:
            action()
        except (ValueError, KeyError, OSError, subprocess.CalledProcessError) as exc:
            print(f"FAIL {label}: {exc}", flush=True)
            result["failed"].append(label)
            return False
        else:
            result["complete"].append(label)
            return True
        finally:
            save()

    save()
    require(shutil.disk_usage(out).free >= 7 * 2**30, "insufficient scratch space")
    result["fixture"] = make_library(library)
    save()
    print("Synthetic manifest:", result["fixture"], flush=True)
    for name, root in roots.items():
        rev = revisions[name]
        env = dict(os.environ, LUMINE_REVISION=rev, LUMINE_HARDWARE_ID="github-windows-synthetic")
        sub = out / name
        sub.mkdir()
        native = sub / "native"
        exe = native / "Lumine.App.exe"
        data = result["arms"][name] = dict(product={}, probes={}, viewer={})

        def invoke(*cmd):
            return run(root, env, *cmd)

        def build():
            invoke("dotnet", "restore", "Lumine.sln")
            for project in ("tests/Lumine.Viewer.Smoke", "tools/Lumine.Viewer.Benchmarks"):
                invoke("dotnet", "build", project, "-c", "Release", "--no-restore")

        def product():
            invoke("dotnet", "publish", "src/Lumine.App/Lumine.App.csproj", "-c", "Release",
                   "-r", "win-x64", "--self-contained", "true", "--no-restore", "-o", native)
            (native / "revision.txt").write_text(rev, encoding="ascii")
            (native / "portable.flag").touch()
            data["exe_sha256"] = sha(exe.read_bytes())
            dest = sub / "session"
            try:
                invoke("pwsh", "-NoProfile", "-NonInteractive", "-File",
                       "build/Run-RealLibraryAcceptance.ps1", "-Exe", exe, "-Library", library,
                       "-OutputDirectory", dest, "-HardwareId", env["LUMINE_HARDWARE_ID"],
                       "-MinimumAssets", "1000", "-BrowseSeconds", "60",
                       "-IdleSeconds", "10", "-MaxFastScrollMs", "1500", "-ThumbnailStorageMode", "MemoryOnly")
            except subprocess.CalledProcessError:
                # Preserve the wrapper's error, not the absence of a passing summary.
                try:
                    product_report(dest, rev, data["product"])
                except (ValueError, KeyError, OSError) as evidence_error:
                    print(f"Product evidence incomplete: {evidence_error}", flush=True)
                raise
            else:
                product_report(dest, rev, data["product"])

        def benchmark(n, rows, path, *flags):
            invoke("dotnet", "tools/Lumine.Viewer.Benchmarks/bin/Release/net10.0/Lumine.Viewer.Benchmarks.dll",
                   "--count", n, "--prefetch-rows", rows, "--output", path, *flags)

        def ordinary(rows):
            d = sub / f"rows{rows}"
            d.mkdir()
            for n in (10000, 50000, 100000):
                path = d / f"viewer-{n}.json"
                benchmark(n, rows, path)
                data["viewer"][f"rows{rows}-{n}"] = metrics(path)
            invoke("pwsh", "-NoProfile", "-NonInteractive", "-File", "build/Test-ViewerPerformance.ps1",
                   "-BenchmarkDirectory", d, "-ExpectedPrefetchRows", rows)

        def frame(case):
            d = sub / case
            d.mkdir()
            opts = {"direct": ["--frame-output", d / "frame.png"],
                    "routed": ["--wheel-evidence-dir", d], "raw": ["--unflushed-wheel-evidence-dir", d]}
            options = opts.get(case)
            if options is None:
                layout, density = case.split("-")
                options = ["--wheel-sequence-evidence-dir", d, "--wheel-sequence-layout", layout,
                           "--wheel-sequence-density", density]
            benchmark(10000, 2, d / "diagnostic.json", *options)
            raster(d, case, data["viewer"])
            if data["viewer"][case].get("exploratory_first_raster_misses"):
                r = data["viewer"][case]["counters"]["wheel_sequence_rendered_unready_max"]
                result["exploratory_density_findings"].append(dict(arm=name, case=case, peak_unready=int(r)))

        if not step(name + ":build", build):
            continue
        step(name + ":smoke", lambda: invoke("dotnet", "tests/Lumine.Viewer.Smoke/bin/Release/net10.0/Lumine.Viewer.Smoke.dll"))
        if name == "candidate":
            for probe in ["0", "2600", "5300", "2600 move", "2600 detach", "5300 idle-stall"]:
                step(name + ":" + probe, lambda: run_probe(root, env, probe, data["probes"]))
        step(name + ":product", product)
        # Source mutation invalidates the matched experiment. Stop before reusing it.
        if not step(name + ":source", lambda: verify_library(library, result["fixture"])):
            break
        for rows in (1, 2):
            step(f"{name}:rows{rows}", lambda: ordinary(rows))
        for case in ("direct", "routed", "raw", "grid-1", "list-1", "grid-0", "grid-2"):
            step(name + ":" + case, lambda: frame(case))
    step("matched-raster", lambda: run(roots["baseline"], os.environ, "pwsh", "-NoProfile",
         "-NonInteractive", "-File", "build/Compare-ViewerSkiaRaster.ps1",
         "-ControlJson", out / "baseline/direct/diagnostic.json",
         "-TrialJson", out / "candidate/direct/diagnostic.json"))
    print("Exploratory density findings:", result["exploratory_density_findings"], flush=True)
    print("Failed checks:", result["failed"], flush=True)
    return 1 if result["failed"] else 0


if __name__ == "__main__":
    sys.exit(main())
