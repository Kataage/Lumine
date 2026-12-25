"""Same runner: old integrated must reproduce excessive edge requests;
corrected candidate must pass original mirrored control and new bounds.
"""
import argparse,hashlib,json,os,subprocess,sys,shutil
from pathlib import Path
from mounted_reference import parse_output,validate,require,write,MARKER
REF="19c7b55d4a4338cd3ea5df17054b5dbe051c61f6"
FIX="bddaa4d771ea93882cfbcbd039dd651f3ccc7dfb"
SMOKE=Path("tests/Lumine.Viewer.Smoke")
PROBE=SMOKE/"MountedBoundaryGuardProbe.cs"
VIEWER=Path("src/Lumine.Viewer/ThumbnailViewerControl.cs")
PROBE_HASH="340b1b3271e506a394b6f4c7645ed9138dfec02b78af8676d88547d658821c85"
VIEWER_HASH={"old":"3348d3b21a6bf70bffe6ca227c09ec42f1d76162d15cba8fdea793e6f7e873e0",
             "corrected":"cceccf50fbf08e4aab5f1de8b685fe6d1a878625899c09113caa278dc1945b81"}
def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()
def git(root,*cmd):return subprocess.check_output(["git",*cmd],cwd=root,encoding="utf8",timeout=30).strip()
def main():
 p=argparse.ArgumentParser()
 for k in ("old","corrected","scratch"):p.add_argument("--"+k,type=Path,required=True)
 a=p.parse_args();a.scratch.mkdir();e=a.scratch/"evidence";e.mkdir()
 m={"old":{},"corrected":{},"old_negative":False,"corrected_pass":False}
 def save():write(e/"manifest.json",m)
 save();require(os.name=="nt","Windows required")
 for k,root,ref in (("old",a.old,REF),("corrected",a.corrected,FIX)):
  require(git(root,"rev-parse","HEAD")==ref and not git(root,"status","--porcelain"),"wrong revision")
  require(sha(root/VIEWER)==VIEWER_HASH[k],"changed product bytes")
 require(sha(a.corrected/PROBE)==PROBE_HASH,"changed corrected test")
 shutil.copyfile(a.corrected/PROBE,a.old/PROBE)
 require(sha(a.old/PROBE)==PROBE_HASH and sha(a.old/VIEWER)==VIEWER_HASH["old"],"old test-only overlay mismatch")
 for k,root in (("old",a.old),("corrected",a.corrected)):
  row=m[k]
  try:
   b=subprocess.run(["dotnet","build",str(SMOKE/"Lumine.Viewer.Smoke.csproj"),"-c","Release","-m:1","-v","minimal"],cwd=root,timeout=180,stdout=subprocess.PIPE,stderr=subprocess.STDOUT)
   print(b.stdout.decode("utf-8",errors="replace"),flush=True);row["build_exit"]=b.returncode;b.check_returncode()
   env=dict(os.environ,LUMINE_MOUNTED_BOUNDARY_GUARD="candidate")
   proc=subprocess.run(["dotnet",str(SMOKE/"bin/Release/net10.0/Lumine.Viewer.Smoke.dll")],cwd=root,env=env,timeout=150,stdout=subprocess.PIPE,stderr=subprocess.STDOUT)
   row["exit"]=proc.returncode
   parsed=parse_output(proc.stdout)
   write(e/(k+"-numeric.json"),parsed)
   text=proc.stdout.decode("utf8",errors="replace")
   print(text,flush=True)
   if k=="old":
    require(proc.returncode!=0 and not parsed["marker_lines"] and len(parsed["rows"])==1 and not parsed["invalid_json"],"old negative missing")
    top=parsed["rows"][0]
    require(top["boundary"]=="top" and top["phase"]=="boundary_after_fixed_idle", "old wrong failure stage")
    extras=[y["Id"] for x,y in zip(top["outsideRequestsBefore"],top["outsideRequestsAfter"],strict=True) if y["Background"]>x["Background"]]
    require(extras and "Clamped outward intent admitted background outside the bounded neighbour range." in text,"old no exact range failure")
    row["extra_ids"]=extras;m["old_negative"]=True
   else:
    row["summary"]=validate(parsed,"candidate",proc.returncode)
    for i in (0,3):
     phase=parsed["rows"][i]
     require(phase["idleProgressiveBefore"]==phase["idleProgressiveAfter"] and
             all(x["Id"]==y["Id"] and x["Background"]==y["Background"] for x,y in zip(phase["outsideRequestsBefore"],phase["outsideRequestsAfter"],strict=True)) and
             phase["BitmapsPredecoded"]-phase["beforeOutwardLookahead"]["BitmapsPredecoded"]==12,"corrected range or idle control")
    m["corrected_pass"]=True
  except (OSError,ValueError,subprocess.SubprocessError,KeyError) as exc:row["error"]=type(exc).__name__
  finally:save()
 return int(not (m["old_negative"] and m["corrected_pass"]))
if __name__=="__main__":sys.exit(main())
