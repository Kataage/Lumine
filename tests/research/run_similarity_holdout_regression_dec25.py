"""Regression rerun of previously observed v2 holdout on exact db7e5cc.
This is not a new blind final evaluation and does not tune thresholds.

Inputs: the verified public upstream files, the calibration JSON ZIP from
Windows Core run 51715803569, and the packaged executable from the same run.
Network is disabled by default. The hosted opt-in fetches only the original
five pinned public source files; it never uploads them or reads user libraries.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
from zipfile import ZipFile

from run_similarity_calibration_843 import ORACLE_SHA256, materialize, sha
from similarity_illustration_score_843 import load, object_without_duplicate_keys, score

CALIBRATION_ARCHIVE_SHA256 = "3d8856e63957517bba63db349f7c08510d3f9cd14e99a8463af3d2e41d0dff4b"
POLICY_SHA256 = "131f34555f6db6ce595b085acd79286a32e8076c75e64fbc065dce6cdd185273"
EXE_SHA256 = "6dff5c960915684c69cb47ba821cc061e77b511b8c22441c0c884e9457a1cb77"
MAX_JSON_BYTES = 524288


def read_unique(data):
    return json.loads(data.decode("utf-8"), object_pairs_hook=object_without_duplicate_keys)


def read_frozen_calibration(archive):
    with archive.open("rb") as stream:
        data = stream.read(MAX_JSON_BYTES + 1)
        if len(data) > MAX_JSON_BYTES or sha(data) != CALIBRATION_ARCHIVE_SHA256:
            raise ValueError("calibration ZIP does not match the frozen CI artifact")
        stream.seek(0)
        with ZipFile(stream) as z:
            expected = {"policy.json", "pilot-result.json", "pilot-calibration-score.json"}
            if set(z.namelist()) != expected or len(z.infolist()) != len(expected):
                raise ValueError("unexpected calibration ZIP contents")
            if any(i.file_size > MAX_JSON_BYTES for i in z.infolist()):
                raise ValueError("oversized calibration report")
            p, b = z.read("policy.json"), z.read("pilot-result.json")
    calibration = read_unique(b)
    if sha(p) != POLICY_SHA256 or any(calibration.get(k) != v for k, v in {
        "split": "calibration", "fixture_sha256": ORACLE_SHA256, "policy_sha256": POLICY_SHA256,
        "program_sha256": EXE_SHA256, "descriptor_version": 1, "total": 64, "ready": 64, "unknown": 0,
    }.items()):
        raise ValueError("calibration is not eligible for a frozen holdout run")
    return p, b


def require_complete(summary):
    exact, coverage = summary["exact"], summary["coverage"]
    if (exact["false_identical"] or exact["missed_exact"] or exact["unknown"]
            or coverage["failed_queries"] or coverage["non_ready"]):
        raise SystemExit("Incomplete or incorrect exact evidence; no holdout acceptance.")


def run(exe, archive, raw, work, evidence, fetch=False):
    if os.name != "nt":
        raise RuntimeError("holdout requires the calibrated Windows NativeAOT executable")
    if exe.name.casefold() != "lumine.app.exe" or not exe.is_file():
        raise ValueError("specify the packaged Windows product executable")
    with exe.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != EXE_SHA256:
            raise ValueError("product binary differs from the calibrated executable")
    inputs = (exe.parent, archive) if fetch else (exe.parent, archive, raw)
    if any(a.is_relative_to(b) or b.is_relative_to(a) for a in (work, evidence)
           for b in inputs) or work.is_relative_to(evidence) or evidence.is_relative_to(work):
        raise ValueError("work and evidence must be separate from each other and each input")
    if work.exists() or evidence.exists() or (not fetch and (raw is None or not raw.is_dir())):
        raise ValueError("work and evidence must be new directories and raw must contain the public input")
    policy_bytes, calibration_bytes = read_frozen_calibration(archive)
    work.mkdir()
    fixture = materialize(work, fetch, raw)
    oracle = load(fixture / "oracle.json")
    require_complete(score(oracle, read_unique(calibration_bytes), "calibration", 10, POLICY_SHA256))
    policy, calibration, data = work / "policy.json", work / "calibration.json", work / "data"
    policy.write_bytes(policy_bytes)
    calibration.write_bytes(calibration_bytes)
    subprocess.run([
        str(exe), "--product-smoke", f"--similarity-pilot={fixture}", "--similarity-split=holdout",
        f"--similarity-policy={policy}", f"--similarity-calibration={calibration}", f"--data-dir={data}",
    ], cwd=exe.parent, check=True, timeout=180)
    report_path = data / "pilot-result.json"
    report = load(report_path)
    if any(report.get(k) != v for k, v in {
        "program_sha256": EXE_SHA256, "fixture_sha256": ORACLE_SHA256, "descriptor_version": 1,
    }.items()):
        raise ValueError("holdout evidence has unexpected provenance")
    summary = {str(k): score(oracle, report, "holdout", k, POLICY_SHA256) for k in (1, 5, 10)}
    # Hosted checkout need not have an artifacts directory yet. Keep the
    # leaf exclusive so an existing report cannot be replaced.
    evidence.mkdir(parents=True)
    (evidence / "pilot-holdout-result.json").write_bytes(report_path.read_bytes())
    (evidence / "pilot-holdout-score.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    (evidence / "policy.json").write_bytes(policy_bytes)
    require_complete(summary["10"])
    print("[similarity-843-holdout-regression] fixed policy evaluated; no new blind acceptance")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    for name in ("exe", "calibration-zip", "work", "evidence"):
        p.add_argument(f"--{name}", type=Path, required=True)
    source = p.add_mutually_exclusive_group(required=True)
    source.add_argument("--raw", type=Path)
    source.add_argument("--fetch-public-inputs", action="store_true")
    args = p.parse_args()
    run(args.exe.resolve(), args.calibration_zip.resolve(), args.raw.resolve() if args.raw else None,
        args.work.resolve(), args.evidence.resolve(), args.fetch_public_inputs)


if __name__ == "__main__":
    main()
