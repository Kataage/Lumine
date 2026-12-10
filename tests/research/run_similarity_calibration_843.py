"""Run one fixed diagnostic calibration of the CC0 pilot on Windows NativeAOT.

Only on explicit opt-in: no holdout collection, no radius tuning, no installed
library input or output, no upload of the fixture, no product runtime change.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import urllib.error
import urllib.parse
import urllib.request

from similarity_illustration_fixture_843 import SOURCES, build
from similarity_illustration_score_843 import load, score

URLS = {
    "allanime-11-28-2020.zip": "https://opengameart.org/sites/default/files/allanime-11-28-2020.zip",
    "tinyrpgfacencharsdemocc0.zip": "https://opengameart.org/sites/default/files/tinyrpgfacencharsdemocc0.zip",
    "02_9.png": "https://opengameart.org/sites/default/files/02_9.png",
    "03_7.png": "https://opengameart.org/sites/default/files/03_7.png",
    "04_7.png": "https://opengameart.org/sites/default/files/04_7.png",
}
ORACLE_SHA256 = "5ad55a076d4f2bf57db9d1229b839ad29437e07d534650a28176a7cb33fdc070"
MAX_DOWNLOAD = 5_000_000
POLICY = {"near_d64": 8, "near_p63": 8, "near_p255": 24, "geometry_p63": 8, "geometry_p255": 24, "limit": 64}


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise urllib.error.HTTPError(req.full_url, code, "unexpected fixture redirect", headers, fp)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def checked_download(name, digest, opener):
    uri = URLS[name]
    parts = urllib.parse.urlparse(uri)
    if parts.scheme != "https" or parts.netloc != "opengameart.org":
        raise ValueError("unexpected fixture origin")
    req = urllib.request.Request(uri, headers={"User-Agent": "Lumine-843-CC0-fixture/1.0"})
    with opener.open(req, timeout=15) as response:
        data = response.read(MAX_DOWNLOAD + 1)
    if not 0 < len(data) <= MAX_DOWNLOAD or sha(data) != digest:
        raise ValueError("fixture download size or digest differs: " + name)
    return data


def materialize(work, fetch, local):
    raw = work / "upstream"
    raw.mkdir()
    opener = urllib.request.build_opener(NoRedirect)
    for _, _, _, name, digest in SOURCES.values():
        if fetch:
            data = checked_download(name, digest, opener)
        else:
            with (local / name).open("rb") as inp:
                data = inp.read(MAX_DOWNLOAD + 1)
            if not 0 < len(data) <= MAX_DOWNLOAD or sha(data) != digest:
                raise ValueError("local fixture size or digest differs: " + name)
        with (raw / name).open("xb") as out:
            out.write(data)
    fixture = work / "fixture"
    build(raw, fixture)
    oracle_hash = sha((fixture / "oracle.json").read_bytes())
    if oracle_hash != ORACLE_SHA256:
        raise ValueError(f"fixture bytes differ from the frozen oracle ({oracle_hash}); stop, do not repin automatically")
    return fixture


def run(exe, work, evidence, fetch, local):
    if os.name != "nt":
        raise RuntimeError("NativeAOT product calibration must run on Windows")
    if exe.name.casefold() != "lumine.app.exe" or not exe.is_file():
        raise ValueError("specify the packaged Windows product executable")
    if evidence.is_relative_to(work) or work.is_relative_to(evidence):
        raise ValueError("evidence directory must be separate from temporary input and catalog")
    if evidence.exists() or work.exists():
        raise ValueError("work and evidence must be new directories")
    work.mkdir()
    fixture = materialize(work, fetch, local)
    policy_file = work / "policy.json"
    policy_bytes = (json.dumps(POLICY, sort_keys=True, separators=(",", ":")) + "\n").encode("ascii")
    policy_file.write_bytes(policy_bytes)
    data = work / "data"
    subprocess.run([str(exe), "--product-smoke", f"--similarity-pilot={fixture}", "--similarity-split=calibration",
                    f"--similarity-policy={policy_file}", f"--data-dir={data}"],
                   cwd=exe.parent, check=True, timeout=180)
    oracle = load(fixture / "oracle.json")
    report = load(data / "pilot-result.json")
    if report.get("fixture_sha256") != ORACLE_SHA256:
        raise ValueError("product reported a different fixture")
    with exe.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != report.get("program_sha256"):
            raise ValueError("product reported a different executable")
    evidence.mkdir()
    (evidence / "policy.json").write_bytes(policy_bytes)
    (evidence / "pilot-result.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    summary = {str(k): score(oracle, report, "calibration", k, sha(policy_bytes)) for k in (1, 5, 10)}
    (evidence / "pilot-calibration-score.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    exact = summary["10"]["exact"]
    coverage = summary["10"]["coverage"]
    print(f"[similarity-843-calibration] ready={coverage['ready']}/{coverage['total']} "
          f"exact_pairs={exact['judged']} (diagnostic radii, no near/geometry acceptance threshold)")
    if exact["false_identical"] or exact["missed_exact"] or exact["unknown"] or coverage["failed_queries"] or coverage["non_ready"]:
        raise SystemExit("Calibration produced incomplete or incorrect exact evidence; see the retained report.")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--exe", type=Path, required=True)
    p.add_argument("--work", type=Path, required=True)
    p.add_argument("--evidence", type=Path, required=True)
    source = p.add_mutually_exclusive_group(required=True)
    source.add_argument("--fetch-public-inputs", action="store_true")
    source.add_argument("--local-raw", type=Path)
    args = p.parse_args()
    run(args.exe.resolve(), args.work.resolve(), args.evidence.resolve(),
        args.fetch_public_inputs, args.local_raw.resolve() if args.local_raw else None)


if __name__ == "__main__":
    main()
