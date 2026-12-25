"""Separate non-generative optical search experiment. No image upload."""
import argparse, hashlib, json, os, pathlib, subprocess, sys
from zipfile import ZipFile
from similarity_illustration_score_843 import load,score
PIN='0e5d392bef0b77595f79a813ce68416b39e3363065ffea2b2399b7821944317a'
MANIFEST='f18216c23402f31bc8a8ec843127a607730971cd28f239f1812258200615e2a7'
POLICY={"near_d64":8,"near_p63":8,"near_p255":24,"geometry_p63":8,"geometry_p255":24,"limit":64}
def sha(path):return hashlib.sha256(path.read_bytes()).hexdigest()
def main():
 p=argparse.ArgumentParser()
 for key in ('exe','work','evidence','previous-zip'):p.add_argument('--'+key,type=pathlib.Path,required=True)
 a=p.parse_args(); exe=a.exe.resolve(); work=a.work.resolve(); evidence=a.evidence.resolve()
 if os.name!='nt' or exe.name.casefold()!='lumine.app.exe' or not exe.is_file():raise ValueError('requires Windows NativeAOT diagnostic product')
 if work==evidence or work.is_relative_to(evidence) or evidence.is_relative_to(work):raise ValueError('work and evidence must not overlap')
 work.mkdir(); evidence.mkdir()
 root=pathlib.Path(__file__).resolve().parent; manifest=root/'doublefree-manifest.json'
 if sha(manifest)!=MANIFEST:raise ValueError('source pin mismatch')
 fixture=work/'fixture'; raw=work/'raw'
 subprocess.run([sys.executable,str(root/'prepare_doublefree_exploratory.py'),'--manifest',str(manifest),'--raw',str(raw),'--out',str(fixture),'--fetch'],check=True,timeout=180)
 oracle_file=fixture/'oracle.json'
 if sha(oracle_file)!=PIN:raise ValueError('independently reproduced oracle did not match explicit fixture pin')
 policy=work/'policy.json'; policy.write_bytes((json.dumps(POLICY,sort_keys=True,separators=(',',':'))+'\n').encode('ascii'))
 data=work/'data'
 r=subprocess.run([str(exe),'--product-smoke',f'--similarity-pilot={fixture}','--similarity-split=calibration',f'--similarity-policy={policy}',f'--data-dir={data}'],cwd=exe.parent,timeout=180)
 report=load(data/'pilot-result.json')
 if report['fixture_sha256']!=PIN or report['program_sha256']!=sha(exe) or report['policy_sha256']!=sha(policy):raise ValueError('runtime evidence pin mismatch')
 oracle=load(oracle_file)
 for f in oracle['images'].values():
  if sha(fixture/f['path'])!=f['sha256']:raise ValueError('fixture changed after execution')
 # Only numeric evidence and the manifest digest, never input art or catalogs.
 (evidence/'policy.json').write_bytes(policy.read_bytes())
 (evidence/'pilot-result.json').write_text(json.dumps(report,indent=2)+'\n',encoding='utf-8')
 results={str(k):score(oracle,report,'calibration',k,sha(policy)) for k in (1,5,10,64)}
 (evidence/'exploratory-score.json').write_text(json.dumps(results,indent=2,sort_keys=True)+'\n',encoding='utf-8')
 (evidence/'provenance.json').write_text(json.dumps(dict(exploratory=True,formal_holdout=False,policy_tuned=False,source='DoubleFree/Truly Sublime CC0 web-sized mirror derivatives',author_page='https://doublefree.itch.io/4-character-sprites-for-visual-novels',mirror_page='https://handy.moe/anime-sprites/doublefree/',source_manifest_sha256=MANIFEST,oracle_sha256=PIN,original_images_uploaded=False),indent=2)+'\n',encoding='utf-8')
 x=results['10'];print('EXPLORATORY DOUBLEFREE',x['coverage'],x['exact'])
 previous=a.previous_zip.resolve()
 if sha(previous)!='993aba43769d8bf5fdf23476496b9d424fe7ed714e73c7ab7ade75f481d77fdd':raise ValueError('prior exact artifact pin mismatch')
 with ZipFile(previous) as z:
  if z.testzip() is not None or set(z.namelist())!={'policy.json','pilot-result.json','exploratory-score.json','provenance.json'}:raise ValueError('prior numeric archive invalid')
  old=json.loads(z.read('pilot-result.json'))
 if old['fixture_sha256']!=PIN or old['policy_sha256']!=sha(policy) or old['program_sha256']!='db5a387385294e6cc92795e3d69173f10b00c3e8b7ead1c870b9057d3210cf5f':raise ValueError('previous program/policy provenance differs')
 baseline_parity=(old['analysis']==report['analysis'] and old['queries']==report['queries'])
 bgfile=data/'background-result.json'
 if not bgfile.is_file():raise ValueError('background query evidence missing')
 bg=load(bgfile)
 (evidence/'background-result.json').write_bytes(bgfile.read_bytes())
 if bg['fixture_sha256']!=PIN or bg['policy_sha256']!=sha(policy) or bg['program_sha256']!=sha(exe):raise ValueError('supplemental provenance mismatch')
 expected={q:q+'-black' for q in ('ang-norm','iris','lucy-norm','pen-norm')}
 expected.update({v:k for k,v in list(expected.items())})
 if set(bg['queries'])!=set(expected):raise ValueError('wrong supplemental query roster')
 ranks=[]
 for q,target in expected.items():
  row=bg['queries'][q]
  if row['expected']!=target:raise ValueError('supplemental pairing mismatch')
  ranks.append(dict(query=q,expected=target,strict_rank=row['strict'].index(target)+1 if target in row['strict'] else None,
                    configured_rank=row['configured'].index(target)+1 if target in row['configured'] else None,
                    strict_count=len(row['strict']),configured_count=len(row['configured']),exact_status=row['exact_status'],
                    primary_ranks_equal=row['primary_ranks_equal'],strict_status=row['strict_status'],configured_status=row['configured_status']))
 summary=dict(previous_primary_parity=baseline_parity,primary_evidence_equal=bg['primary_evidence_equal'],
              all_primary_ranks_equal=bg['all_primary_ranks_equal'],analyzed_before=bg['analyzed_before'],
              analyzed_after=bg['analyzed_after'],transparent=bg['transparent'],opaque=bg['opaque'],unknown=bg['unknown'],
              ranks=ranks,policy_tuned=False,formal_holdout=False)
 (evidence/'background-summary.json').write_text(json.dumps(summary,indent=2)+'\n',encoding='utf-8')
 print('SUPPLEMENTAL DOUBLEFREE',json.dumps(summary))
 if not (baseline_parity and bg['primary_evidence_equal'] and bg['all_primary_ranks_equal'] and
         bg['analyzed_before']==0 and bg['analyzed_after']==bg['primary_ready']==60 and bg['unknown']==0 and
         all(x['strict_rank'] is not None and x['configured_rank'] is not None and x['exact_status']=='Different' and
             x['strict_status']==x['configured_status']=='Compared' and x['primary_ranks_equal'] for x in ranks)):
  raise SystemExit(3)
 if r.returncode or x['coverage']['failed_queries'] or x['coverage']['non_ready'] or x['exact']['false_identical'] or x['exact']['missed_exact'] or x['exact']['unknown']:raise SystemExit(2)
if __name__=='__main__':main()
