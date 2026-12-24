"""Frozen #805 source-only v3 A/B, not owner, product, or release acceptance."""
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

from reduce_source_only import ORDER, summary, pairs, require

BASE = "7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc"
CANON = "0df0faeae85177cf865e2f35b6ccc1d8a1d45e85"
CAN_DIR = Path("tests/research/live_density_843")
HAR_DIR = Path("tests/research/source_only_805")
SMOKE = Path("tests/Lumine.Viewer.Smoke")
BENCH = Path("tools/Lumine.Viewer.Benchmarks")
PATCHES = {
    "source-only-admission-v3.patch":"2313659afe26a7feda09b9d49e9cb8683990dd048423534ed6a0353f1b63b360",
    "source-only-controls-v3.patch":"322ddced636c774984b71425e69ca843689414fabbefe3cfe7af1ebf3a093b8e",
    "source-only-harness-v2.patch":"3e2058c2aace1e64cf7346d5b4b950dcd731db67eb8987f8026995526a00a7c8",
    "cold-wave-harness.patch":"fae85833361c58dfa75b16620e66b35b2d28733b7022491ee9f9d22226fa9e59",
}
OVERLAY = {
    "BurstDensityProbe.cs": "fdcd2588e6730f4acecb895bb655fa049f166fa7",
    "FrozenBurstResidency.cs": "8719f766bfa17a2460dd985461b9ce5d7acbb4e1",
    "HeavyProvider.cs": "a14e59ebb5c8f4e2eaf2f9bea9f43eff517bf43a",
    "LiveDensityProbe.cs": "e4ac7b0b5652ac82de93345e40895422def035d9",
    "Program.cs": "f08e2239b31dd3e40576c8871c3138a0821158f1",
}
LEGACY = [
    "Generate Viewer Core benchmarks",
    "Enforce Viewer performance acceptance",
    "Generate Viewer default two-row benchmarks",
    "Enforce Viewer default two-row performance acceptance",
    "Compare Viewer one-row versus default two-row readiness",
    "Capture Skia-rendered first-scroll frame",
    "Verify actual Skia raster placeholder accounting",
    "Test strict Skia-rendered first-offset A/B policy",
    "Capture genuine headless wheel input and Skia frames",
    "Validate routed wheel input provenance and raster",
    "Capture unflushed raw-wheel first-tick raster evidence",
    "Verify unflushed routed input first-tick raster",
    "Capture routed burst and reverse wheel first rasters",
    "Verify routed burst/reverse first-raster budgets",
    "Capture List-layout routed burst and reverse Skia frames",
    "Verify List-layout burst first-raster and strict resource limits",
]
LABELS = {"fixed", "switch", "immediate", "correct", "blank", "unknown", "wrong"}


def git(root,*args):
    return subprocess.check_output(["git", *map(str,args)], cwd=root, encoding="utf-8", timeout=30).strip()


def identify(root, expected=None):
    head = git(root,"rev-parse","HEAD")
    require(expected is None or head == expected, "wrong pinned revision")
    require(not git(root,"status","--porcelain","--untracked-files=normal"), "dirty input")
    return head


def run(root,*args,timeout,env=None,capture=False):
    return subprocess.run(list(map(str,args)),cwd=root,env=env,timeout=timeout,
                          stdout=subprocess.PIPE if capture else None,
                          stderr=subprocess.STDOUT if capture else None)


def write(path,doc):
    temp=path.with_suffix(".tmp")
    temp.write_text(json.dumps(doc,allow_nan=False,indent=2,sort_keys=True)+"\n",encoding="utf-8")
    temp.replace(path)


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def safe_raw(x):
    if isinstance(x,dict):
        return all(re.fullmatch(r"[A-Za-z_][A-Za-z_0-9]*",k) and safe_raw(v) for k,v in x.items())
    if isinstance(x,list):
        return all(safe_raw(v) for v in x)
    if isinstance(x,str):
        return x in LABELS
    return x is None or isinstance(x,int) or (isinstance(x,float) and math.isfinite(x))


def extract_legacy(workflow,name):
    # Exact named run blocks from the immutable original workflow.
    # Retain every original check, not a reimplementation.
    head="      - name: "+name+"\n"
    require(workflow.count(head)==1, "legacy step missing or duplicated")
    step=workflow.split(head,1)[1].split("\n      - ",1)[0]
    lines=step.splitlines()
    idx=[i for i,line in enumerate(lines) if line.startswith("        run: ")]
    require(len(idx)==1,"unexpected pinned run block")
    i=idx[0]
    command=lines[i].removeprefix("        run: ")
    if command=="|":
        body=[]
        for line in lines[i+1:]:
            if line and not line.startswith("          "):
                break
            body.append(line[10:] if line else "")
        command="\n".join(body).rstrip()
    require(bool(command),"empty legacy run")
    # GitHub's pwsh runner wrapper uses Stop and propagates LASTEXITCODE.
    return "$ErrorActionPreference = 'Stop'\n"+command+"\nif ((Test-Path -LiteralPath variable:\\LASTEXITCODE)) { exit $LASTEXITCODE }\n"


def legacy_numeric(doc):
    known={"True","False","not-captured","direct-scrollviewer-offset",
           "routed-headless-mouse-wheel","routed-pointerwheel-no-auto-flush",
           "routed-pointerwheel-first-raster","grid","list"}
    def valid(v):
        if isinstance(v,(int,float)):
            return not isinstance(v,float) or math.isfinite(v)
        return isinstance(v,str) and (v in known or re.fullmatch(r"-?\d+(?:\.\d+)?",v))
    result={}
    for k,v in doc["metadata"].items():
        if re.fullmatch(r"[a-zA-Z_0-9]+",k) and valid(v):
            result[k]=v
    return {"metadata": result, "measurements": [
        {"name":m["name"],"durationMs":m["durationMs"],
         "before":{k:v for k,v in m["before"].items() if valid(v)},
         "after":{k:v for k,v in m["after"].items() if valid(v)}}
        for m in doc["measurements"] if re.fullmatch(r"[a-zA-Z0-9_.-]+",m["name"])]}


def main():
    a=argparse.ArgumentParser(description=__doc__)
    for flag in ("harness","canonical","frozen","scratch"):
        a.add_argument("--"+flag,type=Path,required=True)
    x=a.parse_args()
    harness,canon,frozen,scratch=[p.resolve() for p in (x.harness,x.canonical,x.frozen,x.scratch)]
    require(not any(scratch.is_relative_to(root) for root in (harness,canon,frozen)),"isolated scratch required")
    scratch.mkdir()
    evidence=scratch/"evidence"
    evidence.mkdir()
    archive=scratch/"frozen.zip"
    fixture=scratch/"fixture"
    deadline=time.monotonic()+20*60
    c,h=canon/CAN_DIR,harness/HAR_DIR
    report=dict(baseline=BASE,canonical=CANON,order=ORDER,attempt_draw_trace=False,observer_perturbation_possible=True,
                os_cache_flushed=False,release_qualified=False,native_fairness_reason_proven=False,
                mechanism_promising=False,fixture_integrity=None,phases={},legacy={a:{} for a in "AB"},
                controls={},logs={},density_records=[dict(trial=i,arm=a,status="not_run") for i,a in enumerate("AB",1)],
                cold_cache_observation="post-drain entries/bytes; peak decode concurrency only",
                records=[dict(trial=i,arm=arm,status="not_run") for i,arm in enumerate(ORDER,1)])
    def save():
        write(evidence/"manifest.json",report)
    def checktime(seconds):
        left=deadline-time.monotonic()
        require(left>0,"time budget expired")
        return min(left,seconds)
    def phase(key,action,target=None):
        statuses=report["phases"] if target is None else target
        print(key,flush=True)
        try:
            checktime(1)
            action()
        except (ValueError,OSError,KeyError,TypeError,subprocess.SubprocessError) as exc:
            statuses[key]=type(exc).__name__
            print(f"FAIL {key}: {exc}",file=sys.stderr,flush=True)
            return False
        else:
            statuses[key]="validated"
            return True
        finally:
            save()

    def inputs():
        require(os.name=="nt" and sys.version_info>=(3,11),"Windows/Python version")
        identify(frozen,BASE)
        identify(canon,CANON)
        report["harness_revision"]=identify(harness)
        report["runner_image"]=os.environ.get("ImageVersion","unknown")
        require(shutil.disk_usage(scratch).free>=7*2**30,"insufficient scratch space")
        for name,digest in PATCHES.items():
            p=(c if name=="cold-wave-harness.patch" else h)/name
            require(hashlib.sha256(p.read_bytes()).hexdigest()==digest,"changed patch")
        for name,blob in OVERLAY.items():
            require(git(canon,"hash-object",c/"overlay"/name)==blob,"wrong canonical overlay blob")
        report["patch_sha256"]=PATCHES
        git(frozen,"archive","--format=zip",f"--output={archive}",BASE)
        sdk=run(frozen,"dotnet","--version",timeout=checktime(15),capture=True)
        sdk.check_returncode()
        report["sdk"]=sdk.stdout.decode("utf-8-sig").strip()
        require(report["sdk"]=="10.0.405","wrong SDK")

    save()
    if not phase("inputs",inputs):
        return 1
    sys.path.insert(0,str(c))
    from summarize_burst import measure
    from run_residency import failure_stage
    env={k:v for k,v in os.environ.items() if k not in (
        "LUMINE_EXACT_TILE_TRACE","LUMINE_EXACT_ATTEMPT_BARRIERS","LUMINE_EXACT_DRAW_CONTROLS",
        "LUMINE_SOURCE_ONLY_ADMISSION")}
    # The artifact remains numeric and path-free; original compiler and
    # control stdout/stderr are preserved in the GitHub job log, including
    # all failures. Record exact bytes hash, exits, and diagnostic codes.
    def logged(key,tree,*cmd,timeout,environ):
        data=b""
        try:
            proc=run(tree,*cmd,timeout=checktime(timeout),env=environ,capture=True)
            data=proc.stdout or b""
            report["logs"][key]={"exit_code":proc.returncode}
            proc.check_returncode()
            return data.decode("utf-8-sig",errors="replace")
        except subprocess.TimeoutExpired as exc:
            data=exc.stdout or b""
            report["logs"][key]={"status":"timeout"}
            raise
        finally:
            log=report["logs"].setdefault(key,{})
            log.update(bytes=len(data),sha256=hashlib.sha256(data).hexdigest(),
                       diagnostic_codes=sorted({code.decode("ascii") for code in
                                                re.findall(rb"\b(?:CS|MSB|NU|IL|CA)\d{4}\b",data)}))
            print(data.decode("utf-8-sig",errors="replace"),flush=True)
            save()

    built={}
    for arm in "AB":
        tree=scratch/arm
        def build():
            with zipfile.ZipFile(archive) as z:
                z.extractall(tree)
            for name in OVERLAY:
                shutil.copyfile(c/"overlay"/name,tree/BENCH/name)
            patches=[c/"cold-wave-harness.patch",h/"source-only-harness-v2.patch"]
            if arm=="B":
                patches.extend([h/"source-only-admission-v3.patch",h/"source-only-controls-v3.patch"])
            for p in patches:
                run(tree,"git","apply","--check",p,timeout=checktime(20)).check_returncode()
                run(tree,"git","apply",p,timeout=checktime(20)).check_returncode()
            marker=b"        var captureFrameOutput ="
            program=(tree/BENCH/"Program.cs").read_bytes()
            old=(frozen/BENCH/"Program.cs").read_bytes()
            require(program[program.index(marker):]==old[old.index(marker):],"original benchmark path changed")
            logged(arm+"_bench_build",tree,"dotnet","build",BENCH/"Lumine.Viewer.Benchmarks.csproj",
                   "-c","Release","-v","minimal",timeout=150,environ=env)
            dll=tree/BENCH/"bin/Release/net10.0/Lumine.Viewer.Benchmarks.dll"
            built[arm]=(tree,dll)
        phase(arm+"_build",build)

    # Focused candidate smoke and two ordinary smoke executions are
    # independent results. Preserve a known-red baseline ordinary smoke;
    # do not rerun to hide it. A red candidate focused control disables
    # that arm's cold/density measurements, but not plain A evidence.
    for arm in "AB":
        if arm not in built:
            report["controls"][arm+"_smoke_build"]="arm_not_built"
            report["controls"][arm+"_ordinary_smoke"]="arm_not_built"
            if arm=="B":
                report["controls"]["B_focused"]="arm_not_built"
            save()
            continue
        tree,_=built[arm]
        smoke_ready=phase(arm+"_smoke_build",lambda:logged(
            arm+"_smoke_compile",tree,"dotnet","build",SMOKE/"Lumine.Viewer.Smoke.csproj",
            "-c","Release","-v","minimal",timeout=150,environ=env),report["controls"])
        dll=tree/SMOKE/"bin/Release/net10.0/Lumine.Viewer.Smoke.dll"
        if smoke_ready:
            phase(arm+"_ordinary_smoke",lambda:logged(
                arm+"_ordinary",tree,"dotnet",dll,timeout=120,environ=env),report["controls"])
            if arm=="B":
                def focused():
                    out=logged("B_focused_source_only",tree,"dotnet",dll,timeout=120,
                               environ=env|{"LUMINE_SOURCE_ONLY_ADMISSION":"1"})
                    require(out.splitlines().count("Source-only admission controls OK")==1,
                            "missing exact focused control marker")
                phase("B_focused",focused,report["controls"])
        else:
            report["controls"][arm+"_ordinary_smoke"]="smoke_not_built"
            if arm=="B":
                report["controls"]["B_focused"]="smoke_not_built"
            save()

    if "A" in built:
        tree,dll=built["A"]
        def fixture_cmd(flag):
            run(tree,"dotnet",dll,"--live-density-root",fixture,flag,1,timeout=checktime(120),env=env).check_returncode()
        prepared=phase("fixture_prepare",lambda:fixture_cmd("--live-density-prepare-only"))
        prepared=prepared and phase("fixture_verify_before",lambda:fixture_cmd("--live-density-verify-only"))
        def measure_arm(record,fixed):
            arm=record["arm"]
            if arm not in built or (arm=="B" and report["controls"].get("B_focused")!="validated"):
                record["status"]="arm_not_built" if arm not in built else "focused_control_not_passed"
                save()
                return
            source,binary=built[arm]
            prefix="cold" if fixed else "density"
            stem=f'{prefix}-{record["trial"]:02d}-{arm}'
            out=scratch/f'raw-{stem}.json'
            record["status"]="running"
            save()
            args=["--burst-density-root",fixture,"--burst-density-mode","fixed" if fixed else "switch",
                  "--burst-density-cold-stage",0,"--burst-density-trace",0,"--output",out]
            if fixed:
                args.extend(["--burst-density-start","immediate"])
            try:
                proc=run(source,"dotnet",binary,*args,timeout=checktime(45),env=env,capture=True)
                record["exit_code"]=proc.returncode
                if proc.returncode:
                    record["failure_stage"]=failure_stage(proc.stdout)
                    print(proc.stdout.decode("utf-8",errors="replace"),file=sys.stderr,flush=True)
                if out.is_file():
                    record["raw_bytes"]=out.stat().st_size
                    record["raw_sha256"]=hashlib.sha256(out.read_bytes()).hexdigest()
                    doc=read(out)
                    require(isinstance(doc,dict) and safe_raw(doc),"non-numeric or pathful raw payload")
                    write(evidence/f"{stem}.json",doc)
                    record["summary"]=summary(doc,arm,measure,fixed=fixed)
                require(proc.returncode==0 and out.is_file(),"probe failed or missing output")
                record["status"]="validated"
            except (ValueError,OSError,KeyError,TypeError,subprocess.SubprocessError) as exc:
                record["status"]=type(exc).__name__
                print(f"FAIL {stem}: {exc}",file=sys.stderr,flush=True)
            finally:
                print(stem,record["status"],flush=True)
                save()
        if prepared:
            # Six fresh processes, same fixture, ordered pairs A B / B A /
            # A B. A never skipped merely because B controls/compile failed.
            for record in report["records"]:
                measure_arm(record,True)
            # Additional fixed density-switch pair, never pooled with the
            # targeted cohort/activation claim.
            for record in report["density_records"]:
                measure_arm(record,False)
            report["fixture_integrity"]=phase("fixture_verify_after",lambda:fixture_cmd("--live-density-verify-only"))

    report["pairs"]=pairs(report["records"])
    report["density_pairs"]=pairs(report["density_records"],order="AB")
    save()

    # Independent exact original gates AFTER the paired cold routes.
    workflow=(frozen/".github/workflows/v2-foundation.yml").read_text()
    scripts=scratch/"legacy-scripts"
    scripts.mkdir()
    for i,name in enumerate(LEGACY,1):
        path=scripts/f"{i:02d}.ps1"
        path.write_text(extract_legacy(workflow,name),encoding="utf-8")
        for arm in "AB":
            if arm not in built:
                report["legacy"][arm][name]="arm_not_built"
                save()
                continue
            tree,_=built[arm]
            phase(name,lambda:run(tree,"pwsh","-NoProfile","-NonInteractive","-File",path,
                                 timeout=checktime(120),env=env).check_returncode(),report["legacy"][arm])
    if len(built)==2:
        phase("original_strict_raster_ab",lambda:run(
            built["A"][0],"pwsh","-NoProfile","-NonInteractive","-File","build/Compare-ViewerSkiaRaster.ps1",
            "-ControlJson",built["A"][0]/"artifacts/viewer-rendered/diagnostic-10000.json",
            "-TrialJson",built["B"][0]/"artifacts/viewer-rendered/diagnostic-10000.json",
            timeout=checktime(45),env=env).check_returncode())
    for arm,(tree,_) in built.items():
        for path in (tree/"artifacts").rglob("*.json"):
            if not (path.name.startswith("viewer-") or path.name=="diagnostic-10000.json"):
                continue
            label="-".join(path.relative_to(tree/"artifacts").parts)
            try:
                write(evidence/f"legacy-{arm}-{label}",legacy_numeric(read(path)))
            except (ValueError,OSError,KeyError,TypeError) as exc:
                report["legacy"][arm][f"numeric_export_{label}"]=type(exc).__name__
    # Expose true legacy peak counters, distinct from the heavy end snapshot.
    report["legacy_peak_counters"]={}
    keys=("max_decoded_bitmap_entries","max_decoded_bitmap_bytes","max_concurrent_bitmap_decodes",
          "peak_working_set_bytes","peak_additional_working_set_bytes","thumbnail_requests",
          "thumbnail_requests_cancelled")
    if len(built)==2:
        for rowsdir in ("benchmarks","benchmarks/viewer-prefetch2"):
            for n in (10000,50000,100000):
                suffix=Path("artifacts")/rowsdir/f"viewer-{n}.json"
                left,right=[built[a][0]/suffix for a in "AB"]
                if left.is_file() and right.is_file():
                    try:
                        aa,bb=[read(p)["metadata"] for p in (left,right)]
                        report["legacy_peak_counters"][f"{rowsdir}-{n}"]={
                            k: {"baseline":int(aa[k]),"candidate":int(bb[k]),
                                "delta":int(bb[k])-int(aa[k])} for k in keys}
                    except (ValueError,OSError,KeyError,TypeError) as exc:
                        report["phases"][f"legacy_peak_export_{rowsdir}-{n}"]=type(exc).__name__
    report["legacy_all_passed"]=all(
        len(report["legacy"][arm])==len(LEGACY) and set(report["legacy"][arm].values())=={"validated"}
        for arm in "AB")
    report["controls_all_passed"]=all(report["controls"].get(k)=="validated" for k in
        ("A_smoke_build","B_smoke_build","A_ordinary_smoke","B_ordinary_smoke","B_focused"))
    report["mechanism_promising"]=(report["fixture_integrity"] is True and all(p["eligible"] for p in report["pairs"])
                                 and all(p["eligible"] for p in report["density_pairs"])
                                 and report["controls_all_passed"]
                                 and report["legacy_all_passed"]
                                 and report["phases"].get("original_strict_raster_ab")=="validated"
                                 and len(report["legacy_peak_counters"])==6)
    save()
    return 0 if report["mechanism_promising"] else 1


if __name__=="__main__":
    sys.exit(main())
