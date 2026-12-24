"""Mounted mirrored boundary correctness witness on frozen Windows Viewer.Smoke."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import re
import subprocess
import sys

BASE = "7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc"
GUARD_REF = "8c1039ce165534c7c48019b3658a14b0322bb59b"
GUARD_BLOB = "bb95a857d7790aeba9b4214f1e6153b8b54d455e"
GUARD_HASH = "214ed10477c42895d61cfc83ed292066d376f219463d2c58deb4a471c1982578"
CONTROL_HASH = "7503cae4da69bd3a51714cebe8e3c2ebf1f03ee1f495e18c418e881e3f8e6826"
SMOKE = Path("tests/Lumine.Viewer.Smoke")
PROGRAM = SMOKE / "Program.cs"
PROBE = SMOKE / "MountedBoundaryGuardProbe.cs"
VIEWER = Path("src/Lumine.Viewer/ThumbnailViewerControl.cs")
PROBE_HASH = "c940ee3953f8e1068dae4583490f7a14de0038940da084f2c4d317b7b1de5b93"
EXPECTED = {
    "reference": {PROGRAM: "2d4006a28d316989136daeaab77794ba95c2525940a9defac6f08984ef42c6a0", VIEWER: "603c134c591f810e514455e00c63fdac9b4ae8edc5700ecb55451e20d3f7c55a", PROBE: PROBE_HASH},
    "candidate": {PROGRAM: "c3182ec4d1fdfcaeb0f239505a095c932ad0645c362dc7985087c69cc45894d8", VIEWER: "3348d3b21a6bf70bffe6ca227c09ec42f1d76162d15cba8fdea793e6f7e873e0", PROBE: PROBE_HASH}
}
MARKER = "Mounted mirrored boundary control OK"
PHASES = ("boundary_after_fixed_idle", "first_inward_layout", "inward_drain")
EVENTS = {"columns_changed", "preparing", "prepared", "index_old", "index_new", "clearing",
          "clearing_prepared_pending"}
LABELS = {BASE, "reference", "candidate", "top", "bottom", *PHASES,
          "unqualified_attachment_history", *EVENTS}


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def file_hash(path):
    return sha(path.read_bytes())


def write(path, doc):
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(doc, allow_nan=False, indent=2, sort_keys=True)+"\n", encoding="utf-8")
    tmp.replace(path)


def git(cwd, *args):
    return subprocess.check_output(["git", *map(str,args)], cwd=cwd, timeout=30,
                                   encoding="utf-8").strip()


def run(cwd, *args, timeout, env=None):
    return subprocess.run(list(map(str,args)), cwd=cwd, timeout=timeout, env=env,
                          stdout=subprocess.PIPE, stderr=subprocess.STDOUT)


def clean(repo, ref=None):
    head = git(repo,"rev-parse","HEAD")
    require(ref is None or ref == head,"wrong pinned revision")
    require(not git(repo,"status","--porcelain","--untracked-files=normal"),"dirty input")
    return head


def numeric_tree(value):
    # Controlled schema labels and synthetic numeric observations only.
    if isinstance(value, dict):
        return all(re.fullmatch(r"[A-Za-z_][A-Za-z_0-9]*", k) and numeric_tree(v)
                   for k,v in value.items())
    if isinstance(value, list):
        return all(numeric_tree(v) for v in value)
    if isinstance(value, str):
        return value in LABELS
    return value is None or isinstance(value,int) or (isinstance(value,float) and math.isfinite(value))


def parse_output(data):
    rows, indices, markers, invalid = [], [], [], []
    for i,line in enumerate(data.decode("utf-8-sig",errors="replace").splitlines()):
        if line == MARKER:
            markers.append(i)
        if not line.lstrip().startswith("{"):
            continue
        try:
            row=json.loads(line)
            require(isinstance(row,dict) and row.get("phase") in (*PHASES,"unqualified_attachment_history")
                    and numeric_tree(row), "unexpected/pathful evidence row")
        except (ValueError,TypeError) as exc:
            # No unexpected strings in artifact; job log retains raw error.
            invalid.append(dict(line_index=i,sha256=sha(line.encode("utf-8")),status=type(exc).__name__))
        else:
            rows.append(row)
            indices.append(i)
    return dict(rows=rows,row_lines=indices,marker_lines=markers,invalid_json=invalid)


def ids(rows, wanted):
    require([r["Id"] for r in rows] == wanted, "exact per-asset record order mismatch")


def residency(rows,wanted,resident):
    ids(rows,wanted)
    require(all(r["Descriptor"] is resident and r["Bitmap"] is resident for r in rows),
            "descriptor/independent bitmap oracle mismatch")


def counts(rows,wanted):
    ids(rows,wanted)
    for r in rows:
        for key in ("Foreground","Background","Interactive","CompletedBackground"):
            require(type(r[key]) is int and r[key]>=0,"invalid provider counter")
        require(r["CompletedBackground"]<=r["Background"],"background completions exceed requests")


def history(s,wanted):
    require(s["Qualified"] is True and s["Preparing"]>0 and s["Prepared"]>0
            and s["TargetHits"]==[] and not (set(wanted)&set(s["EverPossibleIds"])),
            "target was possibly prepared or history incomplete")
    require(0<len(s["Events"])<=4096,"incomplete/overflowed history")
    last=-1
    for event in s["Events"]:
        require(event["Kind"] in EVENTS and event["Ticks"]>=last and event["Ticks"]>0
                and not (set(wanted)&(set(event["PotentialIds"])|set(event["ObservedTileIds"]))),
                "history timestamp/identity")
        require(all(1<=k<=96 for k in event["PotentialIds"]+event["ObservedTileIds"]),
                "out of range history identity")
        last=event["Ticks"]


def geometry(r,boundary):
    columns,first,last=r["columns"],r["first"],r["last"]
    heading=-1 if boundary=="bottom" else 1
    require(columns==6 and 0<=first<=last<16 and
            (last==15 if boundary=="bottom" else first==0), "wrong clamped geometry")
    nearest=first-1 if boundary=="bottom" else last+1
    target=nearest+heading
    require(0<=nearest<16 and 0<=target<16 and r["nearest"]==nearest and r["next"]==target
            and r["heading"]==heading and r["outward"]==-heading,
            "wrong mirrored offscreen ordinal")
    require(r["nearestIds"]==list(range(6*nearest+1,6*nearest+7))
            and r["targetIds"]==list(range(6*target+1,6*target+7)),
            "wrong exact row identity")
    return nearest,r["nearestIds"],r["targetIds"]


def validate_boundary(idle,inward,drain,mode,side):
    for phase,row in zip(PHASES,(idle,inward,drain),strict=True):
        require(row["phase"]==phase and row["mode"]==mode and row["boundary"]==side,
                "phase/mode/boundary mismatch")
    for r in (idle,inward):
        require(r["diagnostic_only"] is True and r["baseline"]==BASE,"wrong diagnostic base")
    nearest,ns,ts=geometry(idle,side)
    geometry(inward,side)
    keys=("columns","first","last","anchorOffset","outward","heading","nearest","next","nearestIds","targetIds")
    require(all(idle[k]==inward[k] for k in keys),"target/geometry changed across observations")
    for row in (idle,inward):
        residency(row["before"],ts,False)
        residency(row["nearestReady"],ns,True)
        residency(row["nextReady"],ts,mode=="candidate")
    history(idle["beforeOutwardHistory"],ts)
    history(idle["priorHistory"],ts)
    old=idle["beforeOutwardHistory"]["Events"]
    require(idle["priorHistory"]["Events"][:len(old)]==old,"nonmonotonic preparation history")
    require(idle["scheduledIdleMs"]==10000 and
            10000<=idle["actualIdleMs"]<=idle["boundaryReadBeginMs"]<=idle["boundaryReadEndMs"],
            "early or unbounded fixed sample")
    pre,post=idle["beforeOutwardLookahead"],idle["afterOutwardLookahead"]
    require(post["LastScheduledDirection"]==idle["outward"]
            and post["LastPredecodeStartIndex"]==6*nearest
            and post["EligibleForPredecode"]>pre["EligibleForPredecode"]
            and post["BitmapsPredecoded"]>pre["BitmapsPredecoded"],
            "no genuine original nearest-row predecode")
    for k in ("LastPredecodeStartIndex","EligibleForPredecode","BitmapsPredecoded"):
        require(idle[k]==inward[k]==post[k],"lookahead witness mismatch")
    tr,bd,ad=(idle["targetRequests"],inward["demandBefore"],inward["demandAfter"])
    for rows in (tr,bd,ad):
        counts(rows,ts)
    require(all(r["Foreground"]==r["Interactive"]==0 and r["CompletedBackground"]>0 for r in tr),
            "missing true source-only opponent control")
    require(tr==bd,"provider state changed before inward input")
    for x,y in zip(bd,ad,strict=True):
        require(all(y[k]>=x[k] for k in ("Foreground","Interactive","Background","CompletedBackground")),
                "nonmonotonic provider counters")
    require(inward["extraBackgroundCalls"]==sum(r["Background"] for r in ad)-sum(r["Background"] for r in bd)
            and inward["outwardEvents"]==1 and type(inward["inwardEvents"]) is int and inward["inwardEvents"]>0,
            "routed request/event mismatch")
    ids(inward["targetBodies"],ts)
    require(all(r["Width"]>0 and r["Height"]>0 for r in inward["targetBodies"]),
            "target body has no extent")
    warm=inward["warm"]
    require(len(warm)==len(ts) and all(type(v) is bool for v in warm),"missing exact warm flags")
    if mode=="candidate":
        require(all(warm) and bd==ad and inward["extraBackgroundCalls"]==0,
                "missing warm reuse or duplicate target speculation")
    # The reference negative is the preceding genuine offscreen cold
    # snapshot; reference warm flags after movement are not a timing test.
    require(drain["drained"] is True and drain["scheduledIdleMs"]==10000
            and drain["actualIdleMs"]>=10000,"final fixed drain")
    return dict(side=side,target_ids=ts,nearest_ids=ns,
                prior_resident=sum(v["Descriptor"] and v["Bitmap"] for v in idle["nextReady"]),
                warm_count=sum(warm),inward_events=inward["inwardEvents"])


def validate(parsed,mode,exit_code):
    require(exit_code==0,"nonzero smoke exit")
    require(not parsed["invalid_json"] and len(parsed["marker_lines"])==1,
            "missing/duplicate success marker or invalid JSON")
    rows=parsed["rows"]
    require(len(rows)==6 and parsed["marker_lines"][0]>max(parsed["row_lines"]),
            "success marker not after all six boundary phases")
    return [validate_boundary(*rows[3*i:3*i+3],mode,side) for i,side in enumerate(("top","bottom"))]


def matched(a,b):
    # Compare identities/geometry only; elapsed times are not speed data.
    for i in (0,3):
        x,y=a["rows"][i],b["rows"][i]
        keys=("columns","first","last","outward","heading","nearest","next","nearestIds","targetIds")
        require(all(x[k]==y[k] for k in keys) and abs(x["anchorOffset"]-y["anchorOffset"])<1,
                "unmatched mirrored boundary geometry")
        u,v=a["rows"][i+1],b["rows"][i+1]
        require(u["inwardEvents"]==v["inwardEvents"],"unmatched fixed inward route")
        for r,s in zip(u["targetBodies"],v["targetBodies"],strict=True):
            require(r["Id"]==s["Id"] and all(abs(r[k]-s[k])<=.5 for k in ("X","Y","Width","Height")),
                    "unmatched exact mounted body")
    return True


def failure_label(data):
    text=data.decode("utf-8",errors="replace")
    known=(
        ("Reference negative missing","reference_negative_missing"),
        ("Candidate failed exact second offscreen row","candidate_second_row_not_resident"),
        ("Candidate did not synchronously reuse","candidate_not_warm_reuse"),
        ("Warm reuse confirmed, but additional target","candidate_duplicate_target_speculation"),
        ("Passive container preparation/clear history incomplete","unqualified_attachment_history"),
        ("Target identity was prepared/possibly attached","prior_target_preparation"),
        ("Target already demanded or resident","prior_target_residency"),
        ("Outward setup was contaminated","contaminated_outward"),
        ("Original bounded plan cannot test","insufficient_original_plan"),
        ("No new real fallback predecode","no_nearest_predecode_witness"),
        ("Even the original nearest valid row failed","nearest_row_failed"),
        ("Target must have completed source-only work","source_only_witness_missing"),
        ("Existing 10-second drain/resource oracle failed","idle_or_cap_failed"),
        ("Outward input did not establish","clamped_intent_failed"),
        ("fully within actual viewport clip","target_not_fully_exposed"),
    )
    return next((label for prefix,label in known if prefix in text),"unclassified")


def logged(cwd,*args,timeout,env=None):
    # Full raw compiler/control output goes to the Actions log; artifact
    # holds only numeric control observations, hashes/status/codes.
    result={"exit_code":None,"timeout":False}
    data=b""
    try:
        proc=run(cwd,*args,timeout=timeout,env=env)
        result["exit_code"]=proc.returncode
        data=proc.stdout or b""
    except subprocess.TimeoutExpired as exc:
        data=exc.stdout or b""
        result["timeout"]=True
    result.update(stdout_bytes=len(data),stdout_sha256=sha(data),
                  diagnostic_codes=sorted({x.decode("ascii") for x in
                      re.findall(rb"\b(?:CS|MSB|NU|IL|CA)\d{4}\b",data)}))
    print(data.decode("utf-8-sig",errors="replace"),flush=True)
    return result,data


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    for key in ("harness","guard","frozen","scratch"):
        parser.add_argument("--"+key,type=Path,required=True)
    args=parser.parse_args()
    h,g,f,s=(getattr(args,k).resolve() for k in ("harness","guard","frozen","scratch"))
    require(not any(s.is_relative_to(root) for root in (h,g,f)),"fresh scratch outside checkouts")
    s.mkdir()
    evidence=s/"evidence"
    evidence.mkdir()
    report=dict(baseline=BASE,guard_ref=GUARD_REF,guard_patch_sha256=GUARD_HASH,
                shared_control_sha256=CONTROL_HASH,diagnostic_only=True,release_qualified=False,
                speed_claim=False,ordinary_suite_executed=False,physical_acceptance_proven=False,
                order=["reference","candidate"],arms={m:{"status":"not_run"} for m in EXPECTED},
                matched_geometry=False,mounted_boundary_control_pass=False)
    def save():
        write(evidence/"manifest.json",report)
    save()
    try:
        require(os.name=="nt" and sys.version_info>=(3,11),"Windows Python version")
        clean(f,BASE)
        clean(g,GUARD_REF)
        report["harness_revision"]=clean(h)
        report["runner_image"]=os.environ.get("ImageVersion","unknown")
        guard=g/"tests/research/live_density_843/boundary-guard.patch"
        control=h/"tests/research/mounted_boundary_805/mounted-boundary-control-v2.patch"
        require(file_hash(guard)==GUARD_HASH and git(g,"hash-object",guard)==GUARD_BLOB
                and file_hash(control)==CONTROL_HASH,"changed exact patch payload")
        sdk=run(f,"dotnet","--version",timeout=20)
        require(sdk.returncode==0 and sdk.stdout.decode("utf-8-sig").strip()=="10.0.405","wrong SDK")
        report["sdk"]="10.0.405"
        report["inputs"]="validated"
    except (ValueError,OSError,subprocess.SubprocessError) as exc:
        report["inputs"]=type(exc).__name__
        print(f"inputs failed: {exc}",file=sys.stderr,flush=True)
        save()
        return 1
    env={k:v for k,v in os.environ.items() if k not in ("LUMINE_MOUNTED_BOUNDARY_GUARD",
         "LUMINE_SOURCE_ONLY_ADMISSION","LUMINE_EXACT_ATTEMPT_BARRIERS","LUMINE_EXACT_DRAW_CONTROLS",
         "LUMINE_EXACT_TILE_TRACE")}
    parsed={}
    for mode in ("reference","candidate"):
        arm=report["arms"][mode]
        tree=s/mode
        arm["status"]="preparing"
        save()
        try:
            # Detached local worktree only. No commit/push, independent
            # exact tree, shared test bytes, candidate guard only.
            git(f,"worktree","add","--detach",tree,BASE)
            clean(tree,BASE)
            for p in ([control] if mode=="reference" else [guard,control]):
                git(tree,"apply","--check","--index",p)
                git(tree,"apply","--index",p)
            git(tree,"diff","--check")
            git(tree,"diff","--cached","--check")
            touched={str(PROGRAM).replace("\\","/"),str(PROBE).replace("\\","/")}
            if mode=="candidate":
                touched.add(str(VIEWER).replace("\\","/"))
            require(set(git(tree,"diff","--cached","--name-only").splitlines())==touched,
                    "unexpected changed source paths")
            for path,digest in EXPECTED[mode].items():
                require(file_hash(tree/path)==digest,"unexpected post-patch bytes")
            arm["post_patch"]="validated"
            save()
        except (ValueError,OSError,subprocess.SubprocessError) as exc:
            arm["status"]="patch_or_checkout_failed"
            arm["failure_kind"]=type(exc).__name__
            print(f"{mode} preparation failed: {exc}",file=sys.stderr,flush=True)
            save()
            continue
        try:
            log,_=logged(tree,"dotnet","build",SMOKE/"Lumine.Viewer.Smoke.csproj",
                         "-c","Release","-v","minimal",timeout=240,env=env)
            arm["build"]=log
            require(log["exit_code"]==0 and not log["timeout"],"smoke build failed")
            arm["status"]="built"
            save()
        except (ValueError,OSError,subprocess.SubprocessError) as exc:
            arm["status"]="build_failed"
            arm["failure_kind"]=type(exc).__name__
            print(f"{mode} build failed: {exc}",file=sys.stderr,flush=True)
            save()
            continue
        try:
            temp=s/(mode+"-temp")
            temp.mkdir()
            # The generated DLL invokes the existing managed Main directly.
            # No ordinary full-suite rerun; only exact opt-in control.
            dll=tree/SMOKE/"bin/Release/net10.0/Lumine.Viewer.Smoke.dll"
            arm["dll_sha256"]=file_hash(dll)
            launch,data=logged(tree,"dotnet",dll,timeout=150,
                               env=env|{"LUMINE_MOUNTED_BOUNDARY_GUARD":mode,
                                        "TEMP":str(temp),"TMP":str(temp)})
            arm["execution"]=launch
            result=parse_output(data)
            parsed[mode]=result
            # Preserve partial valid JSON even on a red/timeout arm.
            write(evidence/(mode+"-raw.json"),result)
            arm["records"]=len(result["rows"])
            arm["marker_count"]=len(result["marker_lines"])
            arm["summary"]=validate(result,mode,launch["exit_code"])
            require(not launch["timeout"],"smoke timeout")
            arm["status"]="validated"
        except (ValueError,OSError,KeyError,TypeError,subprocess.SubprocessError) as exc:
            arm["status"]="control_failed"
            arm["failure_kind"]=type(exc).__name__
            if mode in parsed:
                arm["failure_label"]=failure_label(data)
            print(f"{mode} control failed: {exc}",file=sys.stderr,flush=True)
        finally:
            save()

    if all(report["arms"][m]["status"]=="validated" for m in EXPECTED):
        try:
            report["matched_geometry"]=matched(parsed["reference"],parsed["candidate"])
        except (ValueError,KeyError,TypeError) as exc:
            report["match_failure"]=type(exc).__name__
            print(f"paired geometry failed: {exc}",file=sys.stderr,flush=True)
    report["mounted_boundary_control_pass"]=report["matched_geometry"] and all(
        report["arms"][m]["status"]=="validated" for m in EXPECTED)
    save()
    return 0 if report["mounted_boundary_control_pass"] else 1


if __name__=="__main__":
    sys.exit(main())
