'''In-memory, synthetic SQL planner probe from a repository checkout.

Run: python3 tests/research/similarity_pending_keyset_843.py
No third-party modules; no user data, native decode or Windows measurements.
The four sizes are TOTAL catalog rows, split across four libraries.
Uses a fresh planner with no statistics and checks returned rows are identical.
'''
import re,sqlite3,statistics,time
from pathlib import Path
s=Path('src/Lumine.Library/LibraryRepository.SimilarityPending.cs').read_text()
query=re.search(r'SELECT a.id,a.source_revision.*?ORDER BY a.id LIMIT \$limit',s,re.S)[0].replace('a NOT INDEXED','a')
seek=query.replace('FROM assets a','FROM assets a NOT INDEXED')
for n in (4000,10000,100000,400000):
    c=sqlite3.connect(':memory:')
    c.executescript('''
CREATE TABLE assets(id INTEGER PRIMARY KEY,library_id INTEGER,folder_id INTEGER,relative_path_key TEXT,source_revision INTEGER,file_size INTEGER,modified_at_utc_ticks INTEGER, UNIQUE(library_id,relative_path_key));
CREATE INDEX idx_assets_library_modified_id ON assets(library_id,modified_at_utc_ticks DESC,id DESC);
CREATE INDEX idx_assets_library_folder ON assets(library_id,folder_id);
CREATE TABLE asset_similarity_signature(asset_id INTEGER PRIMARY KEY,source_revision INTEGER,source_size INTEGER,source_modified_utc_ticks INTEGER,source_identity TEXT,descriptor_version INTEGER);
CREATE TABLE asset_technical_metadata(asset_id INTEGER PRIMARY KEY,source_revision INTEGER,source_identity TEXT);
''')
    c.executemany('INSERT INTO assets VALUES(?,?,?,?,1,1,1)',((i,1+(i%4),i%13,str(i)) for i in range(1,n+1)))
    c.executemany("INSERT INTO asset_technical_metadata VALUES(?,1,'x')",((i,) for i in range(1,n+1) if i%257))
    c.executemany("INSERT INTO asset_similarity_signature VALUES(?,1,1,1,'x',1)",((i,) for i in range(1,n+1) if i%257))
    probes=(1,n//2,n-2,n-1500)
    assert all(0 <= offset < n for offset in probes)
    old=[];new=[]
    for after in probes:
        params=dict(library=1,after=after,version=1,limit=2)
        for rep in range(4):
            t=time.perf_counter_ns(); a=c.execute(query,params).fetchall(); old.append((time.perf_counter_ns()-t)/1e6)
            t=time.perf_counter_ns(); b=c.execute(seek,params).fetchall(); new.append((time.perf_counter_ns()-t)/1e6)
            assert a==b
    print(n,'orig median/max ms',round(statistics.median(old),3),round(max(old),3),'seek median/max ms',round(statistics.median(new),3),round(max(new),3))
    if n==400000:
        for name,q in [('orig',query),('seek',seek)]:
            print(name,c.execute('EXPLAIN QUERY PLAN '+q,params).fetchall())
        c.execute('UPDATE assets SET library_id=5 WHERE id=?',(4,))
        for name,q in [('orig',query),('seek',seek)]:
            t=time.perf_counter_ns(); a=c.execute(q,dict(library=5,after=0,version=1,limit=2)).fetchall()
            print('one-row no-work library',name,'ms',round((time.perf_counter_ns()-t)/1e6,3),a)
