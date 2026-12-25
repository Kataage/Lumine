"""Same-runner NativeAOT product wrapper ABBA; ~20 MB synthetic PNGs.
This uses the unchanged far-seek acceptance wrapper, not routed physical scroll.
"""
import argparse,hashlib,json,os,re,shutil,subprocess,sys,time
from pathlib import Path
from prior_product import make_library,verify_library,product_report,require,sha

BASE="7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc"
TRIAL="19c7b55d4a4338cd3ea5df17054b5dbe051c61f6"
ORDER=("reference","candidate","candidate","reference")
def write(p,doc):
    t=p.with_suffix(".tmp");t.write_text(json.dumps(doc,sort_keys=True,indent=2,allow_nan=False)+"\n",encoding="utf-8");t.replace(p)
def git(root,*args):
    return subprocess.check_output(["git",*map(str,args)],cwd=root,encoding="utf-8",timeout=30).strip()
def main():
    p=argparse.ArgumentParser()
    for k in ("reference","candidate","scratch"):p.add_argument("--"+k,type=Path,required=True)
    a=p.parse_args();assert os.name=="nt" and sys.version_info>=(3,11)
    scratch=a.scratch.resolve();scratch.mkdir();e=scratch/"evidence";e.mkdir()
    refs={"reference":BASE,"candidate":TRIAL}
    out=dict(revisions=refs,order=list(ORDER),native_diagnostic=True,physical_qualified=False,release_qualified=False,
             speed_claim=False,os_cache_flushed=False,records=[],builds={})
    deadline=time.monotonic()+21*60
    def save():write(e/"manifest.json",out)
    def run(root,env,*args,timeout):
        remaining=deadline-time.monotonic();require(remaining>0,"runner budget")
        proc=subprocess.run(list(map(str,args)),cwd=root,env=env,timeout=min(remaining,timeout),stdout=subprocess.PIPE,stderr=subprocess.STDOUT)
        print(proc.stdout.decode("utf-8-sig",errors="replace"),flush=True);proc.check_returncode()
    save(); require(shutil.disk_usage(scratch).free>=7*2**30,"insufficient disk")
    roots={k:getattr(a,k).resolve() for k in refs}
    executables={}
    for k,root in roots.items():
        try:
            require(git(root,"rev-parse","HEAD")==refs[k] and not git(root,"status","--porcelain","--untracked-files=normal"),"wrong product revision")
            env=dict(os.environ,LUMINE_REVISION=refs[k],LUMINE_HARDWARE_ID="github-windows-synthetic")
            native=scratch/(k+"-native")
            run(root,env,"dotnet","restore","Lumine.sln",timeout=135)
            run(root,env,"dotnet","publish","src/Lumine.App/Lumine.App.csproj","-c","Release","-r","win-x64","--self-contained","true","--no-restore","-o",native,timeout=240)
            exe=native/"Lumine.App.exe";require(exe.is_file(),"product exe missing")
            (native/"revision.txt").write_text(refs[k],encoding="ascii")
            (native/"portable.flag").touch()
            executables[k]=exe;out["builds"][k]={"status":"ok","exe_sha256":sha(exe.read_bytes())}
        except (ValueError,OSError,subprocess.SubprocessError) as exc:
            out["builds"][k]={"status":type(exc).__name__}
        finally:save()
    if set(executables)!=set(refs):return 1
    library=scratch/"fixture";out["fixture"]=make_library(library);save()
    for block,k in enumerate(ORDER,1):
        root=roots[k];exe=executables[k];env=dict(os.environ,LUMINE_REVISION=refs[k],LUMINE_HARDWARE_ID="github-windows-synthetic")
        dest=scratch/f"block{block}-{k}";record={"block":block,"arm":k,"status":"running","product":{}}
        out["records"].append(record);save()
        try:
            try:
                run(root,env,"pwsh","-NoProfile","-NonInteractive","-File","build/Run-RealLibraryAcceptance.ps1","-Exe",exe,
                    "-Library",library,"-OutputDirectory",dest,"-HardwareId",env["LUMINE_HARDWARE_ID"],
                    "-MinimumAssets","1000","-BrowseSeconds","60","-IdleSeconds","10","-MaxFastScrollMs","1500",
                    "-ThumbnailStorageMode","MemoryOnly",timeout=250)
            except (OSError,subprocess.SubprocessError) as original:
                try:product_report(dest,refs[k],record["product"])
                except (ValueError,KeyError,OSError) as evidence_error:record["evidence_failure"]=type(evidence_error).__name__
                raise original
            product_report(dest,refs[k],record["product"])
            record["status"]="validated"
        except (ValueError,KeyError,OSError,subprocess.SubprocessError) as exc:
            print("FAIL",block,k,type(exc).__name__,flush=True);record["status"]=type(exc).__name__
        finally:save()
        try:verify_library(library,out["fixture"]);record["fixture_unchanged"]=True
        except (OSError,ValueError) as exc:
            record["fixture_unchanged"]=False;save();break
        save()
    return int(len(out["records"])!=4 or any(r["status"]!="validated" or not r.get("fixture_unchanged") for r in out["records"]))
if __name__=="__main__":sys.exit(main())
