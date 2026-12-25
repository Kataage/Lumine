"""Same-runner initial-ready marker attribution for ~20 MB marked PNGs.
Diagnostic-only, plain viewer + real ThumbnailPipeline in headless Skia.
No product publication, no physical display claim or speed acceptance verdict.
"""
import argparse, hashlib, json, math, os, re, shutil, subprocess, sys, time, zipfile
from pathlib import Path
def require(condition,message):
    if not condition:raise ValueError(message)

BASE="bddaa4d771ea93882cfbcbd039dd651f3ccc7dfb"
TRIAL="bddaa4d771ea93882cfbcbd039dd651f3ccc7dfb"
CANON="0df0faeae85177cf865e2f35b6ccc1d8a1d45e85"
RESEARCH=Path("tests/research/live_density_843")
BENCH=Path("tools/Lumine.Viewer.Benchmarks")
DLL=BENCH/"bin/Release/net10.0/Lumine.Viewer.Benchmarks.dll"
BLOCKS=("reference","candidate","candidate","reference")
SCENARIOS=(("fixed-a","fixed","immediate"),("dense-a","dense",None),
           ("fixed-b","fixed","immediate"),("dense-b","dense",None))
OVERLAY=("BurstDensityProbe.cs","FrozenBurstResidency.cs","HeavyProvider.cs","LiveDensityProbe.cs","Program.cs")
LABELS={"blank","correct","unknown","wrong","fixed","immediate","resident","switch","dense",BASE,"7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc"}
EXPECTED_SOURCE={"reference":BASE,"candidate":TRIAL}
EXPECTED_VIEWER={"reference":"cceccf50fbf08e4aab5f1de8b685fe6d1a878625899c09113caa278dc1945b81",
                 "candidate":"cceccf50fbf08e4aab5f1de8b685fe6d1a878625899c09113caa278dc1945b81"}
EXPECTED_PROBE="e1e28a57dad3c061e9cacedf460913696c7d1341e64a14f631aa29f4720052f4"
EXPECTED_PROVIDER="29a9716a7b871ab5c3a75ab92eec6851760c0e46a27ba2a719c66c2be1c85a8b"
WORKERS={"reference":2,"candidate":3}

def sha(p):
    with p.open("rb") as f:return hashlib.file_digest(f,"sha256").hexdigest()

def write(p,obj):
    temp=p.with_suffix(".tmp")
    temp.write_text(json.dumps(obj,indent=2,sort_keys=True,allow_nan=False)+"\n",encoding="utf-8")
    temp.replace(p)

def git(root,*args):
    return subprocess.check_output(["git",*map(str,args)],cwd=root,encoding="utf-8",timeout=45).strip()

def identity(root,expect):
    require(git(root,"rev-parse","HEAD")==expect,"wrong pinned revision")
    require(not git(root,"status","--porcelain","--untracked-files=normal"),"dirty checkout")

def numeric(obj):
    if isinstance(obj,dict):
        return all(re.fullmatch(r"[A-Za-z_][A-Za-z_0-9]*",k) and numeric(v) for k,v in obj.items())
    if isinstance(obj,list):return all(map(numeric,obj))
    if isinstance(obj,str):return obj in LABELS
    return obj is None or isinstance(obj,int) or (isinstance(obj,float) and math.isfinite(obj))

def validated(doc,scenario,arm):
    name,mode,start=scenario
    require(doc["mode"]==mode and doc["initial_columns"]==(9 if mode=="dense" else 6),"wrong scenario")
    require(numeric(doc),"unexpected nonnumeric field")
    provider=doc["provider"]
    require(provider["Processors"]==4 and provider["VipsConcurrency"]==2 and
            provider["WorkerCount"]==WORKERS[arm] and provider["ReservedInteractiveWorkers"]==0,
            "worker count differs")
    require(provider["StorageMode"]==1 and provider["Quality"]==80 and
            provider["MaxWidth"]==provider["MaxHeight"]==256,"quality changed")
    require(doc["geometry_unchanged"] and doc["ThumbnailRequestsFailed"]==doc["TileLoadFailures"]==0,"geometry or tile failure")
    target=set(range(1,2*doc["initial_columns"]+1))
    require(target<=set(doc["expected_ids"]),"initial complete rows missing")
    def classify(frame):
        if frame["ObservedToken"]!=frame["ExpectedToken"]:
            require(frame["Cells"] is None,"stale frame has cell verdict")
            return dict(fresh=False,correct=0,blank=0,wrong=0,unknown=0)
        cells=[v for v in frame["Cells"] if v["ExpectedId"] in target]
        require({v["ExpectedId"] for v in cells}==target and len(cells)==len(target),"lost calibration cells")
        counts={k:sum(v["State"]==k for v in cells) for k in ("correct","blank","wrong","unknown")}
        require(sum(counts.values())==len(target),"unqualified cell result")
        return dict(fresh=True,**counts)
    init=classify(doc["original_initial"])
    require(doc["original_gate"]==(init["fresh"] and init["correct"]==len(target)),"original gate mismatch")
    samples=doc["samples"];require(len(samples)==13,"missing timeline samples")
    rows=[];first_fresh=None;first_correct=None
    for i,s in enumerate(samples):
        require(s["Sequence"]==i,"out-of-order sample")
        f=s["Frame"]; verdict=classify(f)
        clock=f["BeforeReadMs"]-doc["marker_started_ms"]
        require(clock>=0,"negative marker timeline")
        if verdict["fresh"] and first_fresh is None:first_fresh=clock
        if verdict["fresh"] and verdict["correct"]==len(target) and first_correct is None:first_correct=clock
        rows.append(dict(ms=clock,logical_ready=s["LogicalReady"],unready_ids=s["Readiness"]["UnreadyIds"],**verdict))
    return dict(original_gate=doc["original_gate"],original=init,first_fresh_ms=first_fresh,
                first_correct_ms=first_correct,first_fresh_verdict=next((x for x in rows if x["fresh"]),None),
                rows=rows,worker_count=provider["WorkerCount"],peak_working_set_bytes=provider["PeakWorkingSetBytes"],
                process_cpu_ms=provider["CpuMilliseconds"])
def geometry(doc):
    return [doc["initial_columns"],doc["expected_ids"]]

def main():
    p=argparse.ArgumentParser()
    for key in ("reference","canonical","harness","scratch"):p.add_argument("--"+key,type=Path,required=True)
    a=p.parse_args()
    assert os.name=="nt" and sys.version_info>=(3,11),"Windows Python 3.11+ required"
    h=a.harness.resolve()/"tests/research/startup_frame_805"
    canon=a.canonical.resolve()/RESEARCH
    scratch=a.scratch.resolve();scratch.mkdir();e=scratch/"evidence";e.mkdir()
    fixture=scratch/"fixture";raw=scratch/"raw";raw.mkdir()
    report=dict(initial_diagnostic_only=True,prior_gate_not_requalified=True,base=BASE,trial=TRIAL,canonical=CANON,order=list(BLOCKS),scenarios=[v[0] for v in SCENARIOS],release_qualified=False,
                physical_qualified=False,speed_claim=False,os_cache_flushed=False,worker_counts=WORKERS,records=[],builds={},fixture_ok=False,geometry_matched=False)
    deadline=time.monotonic()+21*60
    def save():write(e/"manifest.json",report)
    def run(root,*cmd,timeout=90,env=None):
        remain=deadline-time.monotonic();require(remain>0,"time budget")
        return subprocess.run(list(map(str,cmd)),cwd=root,env=env,timeout=min(timeout,remain),stdout=subprocess.PIPE,stderr=subprocess.STDOUT)
    def command(root,*cmd,timeout=90,env=None):
        r=run(root,*cmd,timeout=timeout,env=env); print(r.stdout.decode("utf-8-sig",errors="replace"),flush=True);r.check_returncode(); return r
    save()
    require(shutil.disk_usage(scratch).free>=7*2**30,"scratch capacity")
    identity(a.canonical.resolve(),CANON)
    require(not git(a.harness.resolve(),"status","--porcelain","--untracked-files=normal"),"dirty harness")
    report["harness_revision"]=git(a.harness.resolve(),"rev-parse","HEAD")
    require(sha(h/"BurstDensityProbe.cs")==EXPECTED_PROBE and sha(h/"HeavyProvider.cs")==EXPECTED_PROVIDER,"changed handoff")
    env={k:v for k,v in os.environ.items() if not k.startswith("LUMINE_EXACT_") and k!="LUMINE_DIAGNOSTIC_WORKERS"}
    reference_env=env|{"LUMINE_DIAGNOSTIC_WORKERS":"2"}
    roots={}
    for name,root in (("reference",a.reference.resolve()),):
        try:
            identity(root,EXPECTED_SOURCE[name])
            z=scratch/(name+".zip")
            git(root,"archive","--format=zip",f"--output={z}","HEAD")
            tree=scratch/name
            with zipfile.ZipFile(z) as zipf:zipf.extractall(tree)
            require(sha(tree/"src/Lumine.Viewer/ThumbnailViewerControl.cs")==EXPECTED_VIEWER[name],"product bytes changed")
            for f in OVERLAY:shutil.copyfile(canon/"overlay"/f,tree/BENCH/f)
            command(tree,"git","apply","--check",canon/"cold-wave-harness.patch",timeout=15)
            command(tree,"git","apply",canon/"cold-wave-harness.patch",timeout=15)
            shutil.copyfile(h/"BurstDensityProbe.cs",tree/BENCH/"BurstDensityProbe.cs")
            shutil.copyfile(h/"HeavyProvider.cs",tree/BENCH/"HeavyProvider.cs")
            require(sha(tree/BENCH/"HeavyProvider.cs")==EXPECTED_PROVIDER,"provider bytes changed")
            require(sha(tree/BENCH/"BurstDensityProbe.cs")==EXPECTED_PROBE,"probe bytes changed")
            command(tree,"dotnet","build",BENCH/"Lumine.Viewer.Benchmarks.csproj","-c","Release","-m:1","-v","minimal",timeout=170)
            roots[name]=tree
            report["builds"][name]={"status":"ok","dll_sha256":sha(tree/DLL)}
        except (ValueError,OSError,subprocess.SubprocessError) as exc:
            report["builds"][name]={"status":type(exc).__name__}
        finally:save()
    if set(roots)!={"reference"}:return 1
    roots["candidate"]=roots["reference"]
    report["builds"]["candidate"]=report["builds"]["reference"]
    save()
    ref=roots["reference"]
    command(ref,"dotnet",ref/DLL,"--live-density-root",fixture,"--live-density-prepare-only",1,timeout=120,env=reference_env)
    manifest=fixture/"lumine-grid-843-solid-v1.sha256"
    report["fixture_manifest_sha256"]=sha(manifest)
    report["fixture_source_count"]=len(manifest.read_text().splitlines())
    require(report["fixture_source_count"]==96,"wrong fixture count")
    docs={}
    for idx,name in enumerate(BLOCKS,1):
        tree=roots[name]
        for scenario in (SCENARIOS if idx in (1,2) else tuple(reversed(SCENARIOS))):
            label,mode,start=scenario
            stem=f"block{idx}-{name}-{label}"
            dest=raw/(stem+".json")
            entry=dict(block=idx,arm=name,scenario=label,status="running")
            report["records"].append(entry);save()
            args=["--burst-density-root",fixture,"--burst-density-mode",mode,"--burst-density-trace",0,
                  "--burst-density-cold-stage",0,"--output",dest]
            if start:args+=["--burst-density-start",start]
            try:
                r=run(tree,"dotnet",tree/DLL,*args,timeout=45,env=env|{"LUMINE_DIAGNOSTIC_WORKERS":str(WORKERS[name]),"LUMINE_DIAGNOSTIC_INITIAL_ONLY":"1"})
                entry["exit_code"]=r.returncode
                if r.returncode:print(r.stdout.decode("utf-8-sig",errors="replace"),flush=True)
                if dest.is_file():
                    doc=json.loads(dest.read_text(encoding="utf-8-sig"))
                    require(numeric(doc),"non-numeric payload")
                    write(e/(stem+".json"),doc)
                    summary=validated(doc,scenario,name)
                    write(e/(stem+"-summary.json"),summary)
                    docs[(idx,label)]=doc

                require(r.returncode==0 and dest.is_file(),"probe exit or missing output")
                entry["status"]="validated"
            except (ValueError,KeyError,TypeError,OSError,subprocess.SubprocessError) as exc:
                print(stem,type(exc).__name__,str(exc),flush=True)
                entry["status"]=type(exc).__name__
            finally:save()
    try:
        command(ref,"dotnet",ref/DLL,"--live-density-root",fixture,"--live-density-verify-only",1,timeout=110,env=reference_env)
        require(sha(manifest)==report["fixture_manifest_sha256"],"fixture manifest changed")
        report["fixture_ok"]=True
        report["geometry_matched"]=all(geometry(docs[i,label])==geometry(docs[j,label]) for i,j in ((1,2),(3,4)) for label,_,_ in SCENARIOS)
    except (KeyError,ValueError,OSError,subprocess.SubprocessError) as exc:print(type(exc).__name__,str(exc),flush=True)
    finally:save()
    return int(not report["fixture_ok"] or not report["geometry_matched"] or len(report["records"])!=16 or any(x["status"]!="validated" for x in report["records"]))

if __name__=="__main__":sys.exit(main())
