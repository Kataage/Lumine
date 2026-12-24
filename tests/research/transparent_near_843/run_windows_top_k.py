"""Isolated synthetic #843 transparent near retrieval control; not release qualification."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import subprocess
import sys

BASE = "7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc"
PATCH_SHA256 = "ee5841f02cf4b29eeecfc75f182fc3235fe5881e341fccef7da8d642a531c531"
SMOKE = "tests/Lumine.Image.NativeAot.Smoke"
PROJ = f"{SMOKE}/Lumine.Image.NativeAot.Smoke.csproj"
MARKER = "[similarity-843-transparent-top-k] PASS "
REPEATS = 3
EXPECTED = {
    "fixture_pngs": 66, "byte_only_control_pngs": 1, "actual_extractor": True,
    "modeled_ids": True, "catalog_import": False, "radius": 0, "matches": 65,
    "limit64_late_id": 66, "displayed": [2, 65], "late_returned": False,
    "diagnostic_limit65_late_rank": 65, "limit64_early_id": 2, "early_rank": 1,
    "selected_decoy_white": 0, "alpha": 255, "black": 255,
    "reexport_same_raster": True, "reexport_exact_bytes": False, "byte_copy_exact": True,
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def parse(stdout):
    records = [line[len(MARKER):] for line in stdout.splitlines() if line.startswith(MARKER)]
    require(len(records) == 1, "expected exactly one successful top-K witness")
    fields = {}
    for entry in records[0].split():
        key, value = entry.split("=", 1)
        require(key in EXPECTED and key not in fields, "unexpected or duplicate witness field")
        if value in ("true", "false"):
            fields[key] = value == "true"
        elif re.fullmatch(r"\d+", value):
            fields[key] = int(value)
        elif re.fullmatch(r"\d+\.\.\d+", value):
            fields[key] = list(map(int, value.split("..")))
        else:
            raise ValueError("unsupported result value")
    require(fields.keys() == EXPECTED.keys() and all(
        type(fields[k]) is type(v) and fields[k] == v for k, v in EXPECTED.items()),
        "transparent fixture/retrieval/byte identity oracle mismatch")
    return fields


def git(cwd, *cmd):
    return subprocess.check_output(["git", *map(str, cmd)], cwd=cwd, encoding="utf-8", timeout=30).strip()


def run(cwd, *cmd, timeout, capture=False, env=None):
    return subprocess.run(list(map(str, cmd)), cwd=cwd, env=env, timeout=timeout,
                          stdout=subprocess.PIPE if capture else None,
                          stderr=subprocess.STDOUT if capture else None)


def identity(root):
    require(not git(root, "status", "--porcelain", "--untracked-files=normal"), "dirty checkout")
    return git(root, "rev-parse", "HEAD")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    for field in ("harness", "frozen", "scratch"):
        p.add_argument("--" + field, type=Path, required=True)
    a = p.parse_args()
    inputs, root, scratch = (path.resolve() for path in (a.harness, a.frozen, a.scratch))
    require(not any(scratch.is_relative_to(path) for path in (inputs, root)), "separate scratch required")
    scratch.mkdir()
    evidence, publish, temp = scratch / "evidence", scratch / "native", scratch / "fixture-temp"
    evidence.mkdir()
    temp.mkdir()
    report = dict(baseline=BASE, patch_sha256=PATCH_SHA256, release_qualified=False,
                  synthetic_only=True, catalog_import=False, modeled_ids=True,
                  diagnostic_limit_not_product_policy=True, phases={},
                  planned_repeats=REPEATS, records=[dict(trial=n, status="not_run")
                                                   for n in range(1, REPEATS+1)])

    def save():
        target = evidence / "manifest.json"
        intermediate = evidence / "manifest.tmp"
        intermediate.write_text(json.dumps(report, allow_nan=False, indent=2, sort_keys=True) + "\n",
                                encoding="utf-8")
        intermediate.replace(target)

    def step(name, fn):
        print(name, flush=True)
        try:
            fn()
        except (ValueError, OSError, subprocess.SubprocessError) as exc:
            report["phases"][name] = type(exc).__name__
            print(f"{name} FAILED: {exc}", file=sys.stderr, flush=True)
            return False
        else:
            report["phases"][name] = "validated"
            return True
        finally:
            save()

    def prepare():
        require(os.name == "nt" and platform.machine().upper() in ("AMD64", "X86_64"),
                "must use Windows x64")
        require(sys.version_info >= (3, 11), "requires Python 3.11+")
        require(identity(root) == BASE, "wrong frozen base")
        report["harness_revision"] = identity(inputs)
        report["runner_image"] = os.environ.get("ImageVersion", "unknown")
        patch = inputs / "tests/research/transparent_near_843/transparent-near-top-k.patch"
        require(hashlib.sha256(patch.read_bytes()).hexdigest() == PATCH_SHA256, "changed handoff patch")
        sdk = run(root, "dotnet", "--version", timeout=20, capture=True)
        sdk.check_returncode()
        report["sdk"] = sdk.stdout.decode("utf-8-sig").strip()
        require(report["sdk"] == "10.0.405", "unexpected SDK")
        for args in (("git", "apply", "--check", patch), ("git", "apply", patch)):
            run(root, *args, timeout=30).check_returncode()
        require(set(git(root, "diff", "--name-only").splitlines()) == {
            f"{SMOKE}/Program.cs", f"{SMOKE}/ImageSimilarityComparison.cs"},
            "not confined to opt-in smoke")

    def build():
        # Same project, RID, Release and self-contained NativeAOT settings as
        # the existing Image smoke. Keep the normal six launches/gates intact.
        run(root, "dotnet", "restore", PROJ, "-r", "win-x64",
            timeout=180).check_returncode()
        run(root, "dotnet", "publish", PROJ, "-c", "Release", "-r", "win-x64",
            "--self-contained", "true", "--no-restore", "-p:PublishAot=true",
            "-o", publish, timeout=420).check_returncode()
        exe = publish / "Lumine.Image.NativeAot.Smoke.exe"
        require(exe.is_file() and not (publish / "Lumine.Image.NativeAot.Smoke.dll").exists(),
                "NativeAOT executable missing or unexpected managed assembly")
        with exe.open("rb") as f:
            report["exe_sha256"] = hashlib.file_digest(f, "sha256").hexdigest()

    save()
    if not step("inputs", prepare) or not step("native_aot_publish", build):
        return 1
    # Generated lossless re-exports and decoys only. The C# probe owns and
    # cleans unique subfolders; Windows fast identity remains mandatory.
    failed = False
    for record in report["records"]:
        n = record["trial"]
        record["status"] = "running"
        text = ""
        save()
        try:
            trial_temp = temp / f"trial-{n:02d}"
            trial_temp.mkdir()
            env = dict(os.environ, TEMP=str(trial_temp), TMP=str(trial_temp))
            launch = run(root, publish / "Lumine.Image.NativeAot.Smoke.exe", "--transparent-near-top-k",
                         timeout=60, capture=True, env=env)
            record["exit_code"] = launch.returncode
            # Never publish raw stdout, stderr, generated PNGs, absolute
            # paths, or executable. GitHub logs retain diagnostics for errors.
            text = launch.stdout.decode("utf-8-sig", errors="replace")
            if launch.returncode != 0:
                record["probe_failure"] = (
                    "windows_fast_identity_unavailable"
                    if "#843 comparison: probe requires the production Windows fast source identity" in text
                    else "probe_assertion"
                    if "#843 comparison:" in text
                    else "nonzero_exit_unclassified")
            require(launch.returncode == 0, "NativeAOT probe returned nonzero")
            record["witness"] = parse(text)
            require(not list(trial_temp.glob("lumine-transparent-top-k-*")),
                    "fixture cleanup incomplete")
        except (ValueError, OSError, subprocess.SubprocessError) as exc:
            record["status"] = type(exc).__name__
            failed = True
            print(f"Trial {n} FAILED: {exc}", file=sys.stderr, flush=True)
            if text:
                print(text, file=sys.stderr, flush=True)
        else:
            record["status"] = "validated"
            print(f"Trial {n}: exact marker fields and all production probe assertions passed", flush=True)
        finally:
            save()
    return int(failed)


if __name__ == "__main__":
    sys.exit(main())
