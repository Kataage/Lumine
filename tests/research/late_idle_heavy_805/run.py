"""Real 20 MB source pipeline, same fixture/worker/cache settings, separate diagnostic only."""
import hashlib, json, os, pathlib, shutil, subprocess, sys

root = pathlib.Path.cwd()
out = pathlib.Path(sys.argv[1]).resolve()
out.mkdir()
fixture = out / 'fixture'
evidence = out / 'evidence'
evidence.mkdir()
dll = root / 'tests/Lumine.Viewer.Smoke/bin/Release/net10.0/Lumine.Viewer.Smoke.dll'
env = dict(os.environ, LUMINE_DIAGNOSTIC_WORKERS='2', LUMINE_LATE_HEAVY_ROOT=str(fixture))
report = {'diagnostic_only': True, 'physical_qualified': False, 'release_qualified': False,
          'os_cache_evicted': False, 'records': [], 'fixture_verified': False}
def save():
    (evidence/'summary.json').write_text(json.dumps(report, indent=2, allow_nan=False)+'\n', encoding='utf-8')
def sha(p):
    with p.open('rb') as f: return hashlib.file_digest(f, 'sha256').hexdigest()
def run(mode, dest=None, timeout=120):
    e = dict(env, LUMINE_LATE_HEAVY=mode)
    if dest: e['LUMINE_LATE_HEAVY_OUTPUT'] = str(dest)
    r = subprocess.run(['dotnet', str(dll)], env=e, stdout=subprocess.PIPE,
                       stderr=subprocess.STDOUT, timeout=timeout)
    print(r.stdout.decode('utf-8', errors='replace'), flush=True)
    return r
save()
assert shutil.disk_usage(out).free > 4*2**30
assert subprocess.check_output(['git','hash-object','--no-filters','src/Lumine.Viewer/ThumbnailViewerControl.cs'],text=True).strip() == '71fb940c02b1333a606c1954dfab9c587ea5ac12'
report['product_viewer_blob'] = '71fb940c02b1333a606c1954dfab9c587ea5ac12'
report['dll_sha256'] = sha(dll)
assert run('prepare').returncode == 0
manifest = fixture / 'lumine-grid-843-solid-v1.sha256'
report['fixture_manifest_sha256'] = sha(manifest)
report['fixture_sources'] = len(manifest.read_text().splitlines())
assert report['fixture_sources'] == 96
modes = ['product-fixed-normal','product-dense-normal',
         'product-fixed-late','product-dense-late',
         'product-dense-late','product-fixed-late',
         'product-dense-normal','product-fixed-normal']
for i, mode in enumerate(modes,1):
    dest = evidence / f'{i:02d}-{mode}.json'
    entry = {'mode': mode, 'status': 'running'}
    report['records'].append(entry)
    save()
    try:
        r = run(mode, dest, timeout=60)
        entry['exit'] = r.returncode
        if r.returncode or not dest.exists():
            entry['status'] = 'process_failed'
            continue
        d = json.loads(dest.read_text())
        p = d['idleProvider']
        assert p['Processors'] == 4 and p['WorkerCount'] == 2 and p['VipsConcurrency'] == 2
        assert p['StorageMode'] == 1 and p['Quality'] == 80 and p['MaxWidth'] == p['MaxHeight'] == 256
        assert p['Count'] == 96 and 20_000_000 <= p['MinimumBytes'] <= p['MaximumBytes'] <= 21_000_000
        assert d['mode'] == mode and d['initialColumns'] == (6 if '-fixed-' in mode else 9)
        expected = set(range(d['target'],min(d['target']+d['initialColumns'],96)))
        assert set(d['near']) <= expected and len(d['near']) == len(set(d['near']))
        assert all(d['target']+d['initialColumns'] <= n < 96 for n in d['after'])
        late = mode.endswith('-late')
        queue = p['Queue']
        drained = all(queue[k] == 0 for k in ('InteractiveQueued','ForegroundQueued','BackgroundQueued','ActiveWorkers'))
        gate = (d['missed'] and d['gateEligible'] == d['gateDecoded'] == 0 and
                d['gateCompleted'] > 0 and d['gateReady'] < d['gateAttached']) if late else True
        near_id = d['target'] + 1
        near_hits = [x for x in p['Requests'] if near_id <= x['Id'] < near_id+d['initialColumns'] and x['Status']==1]
        far_gen = [x for x in p['Requests'] if x['Id'] >= near_id+d['initialColumns'] and x['Status']==0]
        last_near_hit = max((x['StartMs']+x['DurationMs'] for x in near_hits), default=None)
        first_far_gen = min((x['StartMs'] for x in far_gen), default=None)
        ordered = (last_near_hit is not None and first_far_gen is not None and
                   last_near_hit <= first_far_gen and
                   len({x['Id'] for x in near_hits}) == d['initialColumns'])
        valid = (d['geometryMatched'] and d['targetValid'] and d['readyObserved'] and
                 not d['targetAlreadyReady'] and d['scrollReady'] and
                 d['idlePending'] == d['idleDecodes'] == 0 and drained and gate and
                 d['idleBitmapEntries'] <= d['DecodedBitmapEntryLimit'] and
                 d['idleBitmapBytes'] <= d['DecodedBitmapByteLimit'] and
                 set(d['near']) == expected and d['exactReuse'] and
                 (d['earlyNearestRows'] == 1 and ordered if late else d['earlyNearestRows'] == 0))
        entry.update(status='validated' if valid else 'control_invalid', target=d['target'],
                     near=len(d['near']), after=len(d['after']), exactReuse=d['exactReuse'],
                     idleRows=d['idleRows'], sourceComplete=d['sourceComplete'], earlyNearestRows=d['earlyNearestRows'],
                     lastNearHit=last_near_hit, firstFarGeneration=first_far_gen, nearestBeforeFar=ordered,
                     releasedAt=d['releasedAt'], readyMs=d['readyMs'], scrollReadyMs=d['scrollReadyMs'],
                     pending=d['idlePending'], queueDrained=drained, gate=gate,
                     geometryMatched=d['geometryMatched'], alreadyReady=d['targetAlreadyReady'],
                     peakWorkingSet=p['PeakWorkingSetBytes'], cpuMs=p['CpuMilliseconds'],
                     generated=sum(x['Status']==0 for x in p['Requests']),
                     memoryHits=sum(x['Status']==1 for x in p['Requests']),
                     cancelled=sum(x['Status']==-2 for x in p['Requests']))
    except (AssertionError,KeyError,ValueError,TypeError,subprocess.SubprocessError) as ex:
        entry['status'] = type(ex).__name__
        print(type(ex).__name__,str(ex),flush=True)
    finally:
        save()
r = run('verify',timeout=120)
report['fixture_verified'] = r.returncode == 0 and sha(manifest) == report['fixture_manifest_sha256']
save()
sys.exit(0 if report['fixture_verified'] and all(x['status']=='validated' for x in report['records']) else 1)
