"""Same-runner caption duplicate formatting screen for ~20 MB marked PNGs.
Diagnostic-only, plain viewer + real ThumbnailPipeline in headless Skia.
No product publication, no physical display claim or speed acceptance verdict.
"""
import argparse, hashlib, json, math, os, re, shutil, subprocess, sys, time, zipfile
from pathlib import Path
from summarize_heavy import measure, require

BASE="bddaa4d771ea93882cfbcbd039dd651f3ccc7dfb"
TRIAL="bddaa4d771ea93882cfbcbd039dd651f3ccc7dfb"
CANON="0df0faeae85177cf865e2f35b6ccc1d8a1d45e85"
RESEARCH=Path("tests/research/live_density_843")
BENCH=Path("tools/Lumine.Viewer.Benchmarks")
DLL=BENCH/"bin/Release/net10.0/Lumine.Viewer.Benchmarks.dll"
BLOCKS=("reference","candidate","candidate","reference")
SCENARIOS=(("immediate","fixed","immediate"),("dense","dense",None),
           ("resident","fixed","resident"),("rebind","switch",None))
OVERLAY=("BurstDensityProbe.cs","FrozenBurstResidency.cs","HeavyProvider.cs","LiveDensityProbe.cs","Program.cs")
LABELS={"blank","correct","unknown","wrong","fixed","immediate","resident","switch","dense",BASE,"7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc"}
EXPECTED_SOURCE={"reference":BASE,"candidate":TRIAL}
EXPECTED_VIEWER={"reference":"cceccf50fbf08e4aab5f1de8b685fe6d1a878625899c09113caa278dc1945b81",
                 "candidate":"cceccf50fbf08e4aab5f1de8b685fe6d1a878625899c09113caa278dc1945b81"}
EXPECTED_PROBE="6218825142da68c3a0d639b4ec15914ac9ccb72379be0112ff403fe034d493cf"
EXPECTED_PATCH="fecd502994af6f0f35f48eaf2eb7df3c768291c97e45e73211e8e19318f24ee2"
EXPECTED_PATCHED="1890a5dc5405b505ef5003cac105b69822969012a68ba329206b5782be926529"
EXPECTED_REDUCER="b2af87df29b288aec951f671c91d3a554267d89708942bda966c25cfe8c44912"
EXPECTED_PROVIDER="29a9716a7b871ab5c3a75ab92eec6851760c0e46a27ba2a719c66c2be1c85a8b"
WORKERS={"reference":2,"candidate":2}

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
    require(doc["mode"]==mode and doc["start_condition"]==start,"wrong predeclared scenario")
    require(doc["exact_cold_attempts"] is None and doc["exact_tile_trace"] is None,"trace enabled")
    require(numeric(doc),"unexpected string or nonfinite measurement")
    res=measure(doc)
    provider=doc["provider"]
    require(provider["Processors"]==4 and provider["VipsConcurrency"]==2 and
            provider["WorkerCount"]==WORKERS[arm] and provider["ReservedInteractiveWorkers"]==0,
            "not matching worker-only screen")
    require(provider["StorageMode"]==1 and provider["Quality"]==80 and
            provider["MaxWidth"]==provider["MaxHeight"]==256,
            "thumbnail quality/geometry/storage changed")
    require(provider["QueueCapacity"]==256 and
            all(v==0 for v in provider["Queue"].values()) and
            provider["Memory"]["ByteLimit"]==1073741824 and
            provider["Memory"]["EncodedBytes"]<=provider["Memory"]["ByteLimit"],
            "queue not drained or encoded cache budget changed")
    require(provider["PeakWorkingSetBytes"]>0 and provider["CpuMilliseconds"]>0,"missing process counters")
    cap=doc["caption_work"]
    require(cap["ControlVerified"] and cap["Candidate"]==(arm=="candidate"),"caption control/arm")
    require(cap["Calls"]==cap["Formatted"]+cap["Skipped"] and cap["Eligible"]<=cap["Calls"] and
            (cap["Skipped"]==cap["Eligible"] if arm=="candidate" else cap["Skipped"]==0),
            "inconsistent caption counters")
    res["caption_work"]=cap
    res["workers"]=provider["WorkerCount"]
    res["peak_working_set_bytes"]=provider["PeakWorkingSetBytes"]
    res["process_cpu_ms"]=provider["CpuMilliseconds"]
    res["vips_concurrency"]=provider["VipsConcurrency"]
    require(doc["drained"] and doc["ThumbnailRequestsFailed"]==doc["TileLoadFailures"]==0,"failed thumbnail or final drain")
    cache=doc["cache"]
    require(cache["DecodedBitmapEntries"]<=cache["DecodedBitmapEntryLimit"] and
            cache["DecodedBitmapBytes"]<=cache["DecodedBitmapByteLimit"] and cache["PeakConcurrentBitmapDecodes"]<=2,"cache/resource cap exceeded")
    require(res["settled_marker_fresh"] and res["settled"].get("correct",0)==len(doc["top_ids"]),"settled IDs not all correct")
    pre=doc["pre_burst"]
    if start:
        require(pre is not None and pre["TargetIds"]==list(range(31,37)) and pre["AnchorIntersectingIds"]==[],"exact target mismatch")
        require(pre["PollCount"]>=1 and (start!="immediate" or pre["PollCount"]==1),"invalid residency setup")
        if start=="resident":
            require(type(pre["ResidentConditionMet"]) is bool,"missing warm condition")
        else:require(pre["ResidentConditionMet"] is None,"unexpected gating")
        res["resident_condition_met"]=pre["ResidentConditionMet"]
        res["resident_at_first_input"]=sum(e["HasDescriptor"] and e["HasBitmap"] for e in pre["BeforeFirstInput"]["Entries"])
    else:require(pre is None,"unexpected start control")
    rows=[]
    for step in doc["steps"]:
        for fr in ("Raw","First","Later"):
            f=step[fr]
            if f is not None:
                require(step["InputTicks"]<=f["RenderStartTicks"]<=f["BeforeReadTicks"]<=f["AfterReadTicks"],"nonmonotonic raster timestamps")
        # Preserve new, not repeated visible target IDs; both directions.
        ready=step["FirstReadiness"]
        for ident in step["NewIds"]:
            r={"id":ident,"generation":step["Generation"],"direction":step["Direction"],
               "warm":ident in ready["WarmIds"],"unready":ident in ready["UnreadyIds"]}
            for k in ("Raw","First","Later"):
                f=step[k]
                if f is None:r[k]="deadline_skipped"
                elif f["Cells"] is None:r[k]="stale"
                else:
                    cells=[c for c in f["Cells"] if c["ExpectedId"]==ident]
                    require(len(cells)==1,"lost new ID")
                    r[k]=cells[0]["State"]
            rows.append(r)
    if mode=="fixed":
        seen=[ident for step in doc["steps"] for ident in step["NeverVisibleIds"] if 25<=ident<=36]
        require(sorted(seen)==list(range(25,37)),"missing exact cold-wave first exposures")
    res["new_ids"]=rows
    res["cancelled"]=doc["ThumbnailRequestsCancelled"]
    res["source_counters"]=doc["sources"]
    res["provider_request_counts"]={str(s):sum(row["Status"]==s for row in doc["provider"]["Requests"]) for s in (-2,-1,0,1)}
    # Final route explicitly returns to top with outward intent. At this
    # default Grid policy the opposite source horizon is two rows. Compare
    # provider monotonic start stamps with the final input on its clock,
    # beyond the original 300ms idle delay; preserve all admitted IDs.
    last=doc["steps"][-1]
    look=doc["lookahead"]
    require(last["Direction"]==-1 and abs(last["Offset"])<1
            and look["LastScheduledDirection"]==-1 and look["LastScheduledRow"]==0,
            "unqualified final outward schedule")
    start=look["LastPredecodeStartIndex"]
    require(start>=0 and start%doc["columns"]==0,"unqualified final predecode row")
    bound=start+2*doc["columns"]
    freq=doc["TickFrequency"]
    require(freq==doc["provider"]["Frequency"],"clock mismatch")
    final_provider_ms=(last["InputTicks"]-doc["provider"]["OriginTicks"])*1000/freq
    late=[v for v in doc["provider"]["Requests"] if v["Priority"]==2 and
          v["Id"]>bound and v["StartMs"]>final_provider_ms+300]
    res["late_outside_background_ids"]=[v["Id"] for v in late]
    res["final_top_max_source_id"]=bound
    res["generated"]=doc["provider"]["Pipeline"]["Generated"]
    return res

def geometry(doc):
    return [doc["initial_columns"],doc["columns"],doc["top_ids"],
            [[s["Generation"],s["Direction"],s["ExpectedIds"],s["NewIds"],s["NeverVisibleIds"]] for s in doc["steps"]]]

def main():
    p=argparse.ArgumentParser()
    for key in ("reference","canonical","harness","scratch"):p.add_argument("--"+key,type=Path,required=True)
    a=p.parse_args()
    assert os.name=="nt" and sys.version_info>=(3,11),"Windows Python 3.11+ required"
    h=a.harness.resolve()/"tests/research/caption_screen_805"
    canon=a.canonical.resolve()/RESEARCH
    scratch=a.scratch.resolve();scratch.mkdir();e=scratch/"evidence";e.mkdir()
    fixture=scratch/"fixture";raw=scratch/"raw";raw.mkdir()
    report=dict(base=BASE,trial=TRIAL,canonical=CANON,order=list(BLOCKS),scenarios=[v[0] for v in SCENARIOS],release_qualified=False,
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
    require(sha(h/"BurstDensityProbe.cs")==EXPECTED_PROBE and sha(h/"summarize_heavy.py")==EXPECTED_REDUCER and sha(h/"HeavyProvider.cs")==EXPECTED_PROVIDER and sha(h/"caption-probe.patch")==EXPECTED_PATCH,"changed handoff")
    env={k:v for k,v in os.environ.items() if not k.startswith("LUMINE_EXACT_") and k not in ("LUMINE_DIAGNOSTIC_WORKERS","LUMINE_DIAGNOSTIC_CAPTION_SKIP")}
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
            command(tree,"git","apply","--check",h/"caption-probe.patch",timeout=15)
            command(tree,"git","apply",h/"caption-probe.patch",timeout=15)
            # Canonical benchmark patch only instruments Viewer when enabled;
            # ensure no unexpected changes in the exact Viewer file before probe.
            require(sha(tree/"src/Lumine.Viewer/ThumbnailViewerControl.cs")==EXPECTED_PATCHED,"unexpected patched viewer bytes")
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
                r=run(tree,"dotnet",tree/DLL,*args,timeout=45,env=env|{"LUMINE_DIAGNOSTIC_WORKERS":"2","LUMINE_DIAGNOSTIC_CAPTION_SKIP":str(int(name=="candidate"))})
                entry["exit_code"]=r.returncode
                if r.returncode:print(r.stdout.decode("utf-8-sig",errors="replace"),flush=True)
                if dest.is_file():
                    doc=json.loads(dest.read_text(encoding="utf-8-sig"))
                    require(numeric(doc),"non-numeric payload")
                    write(e/(stem+".json"),doc)
                    summary=validated(doc,scenario,name)
                    write(e/(stem+"-summary.json"),summary)
                    docs[(idx,label)]=doc
                    require(not summary["late_outside_background_ids"],
                            "corrected revision requested background beyond clamped top range")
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
