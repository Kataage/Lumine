"""Fail-closed source-only admission diagnostic, not physical or release approval."""
import math
from collections import Counter
from statistics import median

ORDER = "ABBAAB"
NEAR = set(range(25, 31))
LATER = set(range(31, 37))
TARGETS = NEAR | LATER
FRAMES = ("Raw", "First", "Later")
ROUND_MS = .001  # telemetry serialization rounding, never a timing tolerance


def require(ok, why):
    if not ok:
        raise ValueError(why)


def quality(values):
    require(bool(values) and all(math.isfinite(v) and v >= 0 for v in values), "invalid timing")
    return dict(count=len(values), median=median(values),
                p95=sorted(values)[math.ceil(.95*len(values))-1], max=max(values))


def colors(frame):
    if frame is None or frame["ExpectedToken"] != frame["ObservedToken"]:
        return None
    require(frame["Cells"] is not None, "missing fresh cells")
    return {c["ExpectedId"]:c["State"] for c in frame["Cells"]}


def state(frame,asset):
    cs=colors(frame)
    return "deadline_skipped" if frame is None else "stale" if cs is None else cs[asset]


def phase_bracket(r,gesture):
    # Plain provider trace includes unmeasured scheduler gaps; never
    # equate these conservative intervals to actual worker/dequeue events.
    start,end=r["StartMs"],r["StartMs"]+r["DurationMs"]
    result=dict(id=r["Id"],priority=r["Priority"],start_ms=start-gesture,end_ms=end-gesture,bounded=False)
    w=r["Phases"]
    if w is None:
        return result
    a,q,m,k,n,e=(w[t] for t in ("QueueAdmissionMilliseconds","WorkerQueueMilliseconds",
                               "SourceMetadataMilliseconds","SourceKeyWaitMilliseconds",
                               "NativeSetupMilliseconds","RenderEncodeMilliseconds"))
    require(all(math.isfinite(x) and x>=0 for x in (a,q,m,k,n,e)),"invalid phase times")
    lower=start+a+q-ROUND_MS
    upper=end-m-k-n-e+ROUND_MS
    if lower>upper:
        return result
    result.update(bounded=True,worker_lower=lower-gesture,worker_upper=upper-gesture,
                  queue_latest=upper-q+ROUND_MS-gesture,native_lower=lower+m+k-gesture,
                  native_upper=end-n-e+ROUND_MS-gesture)
    return result


def fairness(doc):
    p=doc["provider"]
    f=doc["TickFrequency"]
    require(p["Frequency"]==f>0,"incompatible phase clock")
    gesture=(doc["steps"][0]["InputTicks"]-p["OriginTicks"])*1000/f
    require(gesture>=0,"gesture before provider origin")
    rows=[phase_bracket(r,gesture) for r in p["Requests"] if r["Status"]==0]
    fg=[r for r in rows if r["priority"]==1 and r["id"] in (29,30)]
    bg=[r for r in rows if r["priority"]==2 and r["id"] not in NEAR]
    complete=({r["id"] for r in fg}=={29,30} and len(fg)==2 and all(r["bounded"] for r in fg+bg))
    overlaps,targets=[],[]
    for a in fg:
        if not a["bounded"]:
            continue
        for b in bg:
            if b["bounded"] and b["worker_lower"]>=a["queue_latest"] and b["worker_upper"]<=a["worker_lower"]:
                q=[a["id"],b["id"]]
                overlaps.append(q)
                if b["id"] in (31,32):
                    targets.append(q)
    # Requeue/borrow and cancelled rows are not exact phase witnesses.
    return dict(phase_timing_complete=complete,gesture_provider_ms=gesture,generated_brackets=rows,
                overlap_pairs=overlaps,targeted_pairs=targets,
                unrelated_bg_before_gesture=sorted({r["id"] for r in bg if r["bounded"] and r["worker_upper"]<0}),
                interpretation="phase bounds compatible with overlap; actual queue residency/worker fairness-reason unproven")


def activation(doc,arm,fixed):
    require("render_priority_lane" not in doc,"mixed Render mechanism")
    ev=doc["source_only_admission"]
    if arm=="A":
        require(ev is None,"baseline source-only traced")
        return dict(verified=False,not_applicable=True)
    require(isinstance(ev,dict),"missing candidate admission/plan evidence")
    p,a=ev["Plans"],ev["Admission"]
    for k in ("Plans","LastCount","FirstCount","FirstTicks"):
        require(type(p[k]) is int and p[k]>=0,"bad plan counter")
    for k in ("DeferredRequests","BacklogReleased","MovementReleased","DeadlineReleased","JoinedDemandReleased",
              "PromotionBypasses","StaleSpeculativeSkipped","FirstDeferredSourceRevision","FirstDeferredTicks"):
        require(type(a[k]) is int and a[k]>=0,"bad admission counter")
    require(ev["Sources"]==doc["sources"] and ev["InFlightThumbnailRequests"]==0
            and 0<=ev["ReadyTiles"]<=ev["AttachedTiles"],"inconsistent after-drain source evidence")
    tick=doc["steps"][0]["InputTicks"]
    verified=(p["Plans"]>0 and p["FirstStartIndex"]==30 and p["FirstCount"]==6
              and a["DeferredRequests"]>0 and a["FirstDeferredAssetId"] in LATER
              and a["FirstDeferredSourceRevision"]==1 and doc["OriginTicks"]<=p["FirstTicks"]<=a["FirstDeferredTicks"]<tick)
    return dict(verified=verified,not_applicable=not fixed,plans=p,admission=a,first_gesture_ticks=tick)


def next_correct(steps,j,asset):
    start=steps[j]["First"]["BeforeReadTicks"]
    for i in range(j,len(steps)):
        s=steps[i]
        if asset not in s["ExpectedIds"]:
            break
        for name in ("First","Later"):
            if state(s[name],asset)=="correct":
                ticks=s[name]["BeforeReadTicks"]-start
                require(ticks>=0,"nonmonotonic natural raster")
                return dict(generation=s["Generation"],phase=name,ticks=ticks)
    return None


def summary(doc,arm,canonical_measure,fixed=True):
    canonical=canonical_measure(doc)
    require((doc["width"],doc["height"])==(1200,850),"wrong viewport")
    require(doc["exact_tile_trace"] is None and doc["exact_cold_attempts"] is None
            and doc.get("exact_cold_draws") is None,"attempt/Draw trace enabled")
    if fixed:
        require(doc["mode"]=="fixed" and doc["start_condition"]=="immediate"
                and doc["pre_burst"]["PollCount"]==1,"wrong immediate arm")
    else:
        require(doc["mode"]=="switch" and doc["start_condition"] is None and doc["pre_burst"] is None,
                "wrong density arm")
    provider=doc["provider"]
    require(provider["MinimumBytes"]==provider["MaximumBytes"]==20_195_221,"wrong fixture")
    require(doc["drained"] and doc["InFlightThumbnailRequests"]==doc["ActiveBitmapDecodes"]==0
            and not any(provider["Queue"].values()),"idle drain")
    require(doc["ThumbnailRequestsFailed"]==doc["TileLoadFailures"]==provider["Pipeline"]["Failed"]==0,
            "tile/source failure")
    require(canonical["settled_marker_fresh"] and canonical["settled"]=={"correct":24},"settle identity")
    cache=doc["cache"]
    require(0<=cache["DecodedBitmapEntries"]<=cache["DecodedBitmapEntryLimit"]==2048
            and 0<=cache["DecodedBitmapBytes"]<=cache["DecodedBitmapByteLimit"]==1073741824
            and 0<=cache["PeakConcurrentBitmapDecodes"]<=2,"heavy decoded cap")
    require(0<=provider["Memory"]["EncodedBytes"]<=provider["Memory"]["ByteLimit"]==1073741824,"encoded cap")
    requests=provider["Requests"]
    require(all(r["Priority"] in (0,1,2) and r["Status"] in (-2,0,1) and 1<=r["Id"]<=96
                and math.isfinite(r["DurationMs"]) and r["DurationMs"]>=0 for r in requests),"source trace")
    generated_ids=Counter(r["Id"] for r in requests if r["Status"]==0)
    require(generated_ids and all(n==1 for n in generated_ids.values()),"duplicate generated immutable source")
    priorities={}
    for p in (0,1,2):
        rows=[r for r in requests if r["Priority"]==p]
        phases=[r["Phases"] for r in rows if r["Phases"] is not None]
        generated=[r for r in rows if r["Status"]==0]
        require(all(r["Phases"] is not None for r in generated),"generated source lacks queue phases")
        priorities[str(p)]=dict(requests=len(rows),unique_ids=len({r["Id"] for r in rows}),generated=len(generated),
            generated_ids=sorted(r["Id"] for r in generated),hits=sum(r["Status"]==1 for r in rows),
            cancelled=sum(r["Status"]==-2 for r in rows),phase_samples=len(phases),
            duration=quality([r["DurationMs"] for r in rows]) if rows else None,
            queue={k:quality([ph[k] for ph in phases]) if phases else None
                   for k in ("QueueAdmissionMilliseconds","WorkerQueueMilliseconds")})
    require(priorities["1"]["phase_samples"]>0,"foreground phases absent")
    frames,geometry,missing=[],[],[]
    def observe(gen,name,frame):
        cs=colors(frame)
        if cs is None:
            missing.append([gen,name,"missing" if frame is None else "stale"])
            return
        require(all(v!="wrong" for v in cs.values()),"wrong asset raster")
        frames.append([gen,name,cs])
        geometry.append([gen,name,[[c["ExpectedId"],c["X"],c["Y"]] for c in frame["Cells"]]])
    require(doc["initial"]["ExpectedToken"]==0 and doc["rebind"]["ExpectedToken"]==1,"setup marker plan")
    if colors(doc["rebind"]) is not None:
        require(list(colors(doc["rebind"]))==doc["top_ids"],"wrong rebind IDs")
    observe(0,"Initial",doc["initial"])
    observe(0,"Rebind",doc["rebind"])
    exact={}
    late=[]
    steps=doc["steps"]
    for j,s in enumerate(steps):
        for name in FRAMES:
            f=s[name]
            if f is not None:
                require(s["InputTicks"]<=f["RenderStartTicks"]<=f["BeforeReadTicks"]<=f["AfterReadTicks"],"frame clock")
            observe(s["Generation"],name,f)
        if s["FirstDoneMs"]>s["LaterTargetMs"]:
            late.append(s["Generation"])
        if fixed:
            ids=set(s["NeverVisibleIds"])&TARGETS
            if ids:
                require((s["Generation"]==1 and ids==NEAR) or (s["Generation"]==5 and ids==LATER),
                        "wrong exact gen1/gen5 exposure")
            for k in ids:
                require(str(k) not in exact,"duplicate first exposure")
                exact[str(k)]=dict(generation=s["Generation"],first=state(s["First"],k),
                                   later=state(s["Later"],k),next_correct=next_correct(steps,j,k))
    if fixed:
        require(set(map(int,exact))==TARGETS,"incomplete near/later target IDs")
    intervals=[b["InputMs"]-a["InputMs"] for a,b in zip(steps,steps[1:])]
    return dict(canonical=canonical,fixed=fixed,activation=activation(doc,arm,fixed),
        fairness=fairness(doc) if fixed else None,exact=exact,frames=frames,geometry=geometry,missing=missing,
        startup=dict(initial_ms=doc["initial"]["AtMs"],rebind_ms=doc["rebind_ms"],gesture_ms=steps[0]["InputMs"]),
        input=dict(lateness=quality([s["LatenessMs"] for s in steps]),interval_deviation=quality([abs(v-50) for v in intervals]),
                   first_completion=quality([s["FirstDoneMs"]-s["TargetMs"] for s in steps]),
                   first_late_steps=late,intervals=intervals,lateness_per_step=[s["LatenessMs"] for s in steps]),
        native=dict(priorities=priorities,workers=provider["WorkerCount"],queue_capacity=provider["QueueCapacity"],
                    reserved=provider["ReservedInteractiveWorkers"],storage=provider["StorageMode"],quality=provider["Quality"],
                    width=provider["MaxWidth"],height=provider["MaxHeight"],pipeline=provider["Pipeline"],memory=provider["Memory"]),
        decoded=cache,sources=doc["sources"],cancellations=doc["ThumbnailRequestsCancelled"],frequency=doc["TickFrequency"])


def compare(a,b):
    failures=[]
    def check(ok,why):
        if not ok:
            failures.append(why)
    require(a["fixed"]==b["fixed"],"mixed density/fixed comparison")
    cohorts={}
    check(a["frequency"]==b["frequency"],"clock mismatch")
    ma={(i,t) for i,t,_ in a["missing"]}
    mb={(i,t) for i,t,_ in b["missing"]}
    check(mb.issubset(ma),"additional stale/missed capture")
    fa={(i,t):d for i,t,d in a["frames"]}
    fb={(i,t):d for i,t,d in b["frames"]}
    ga={(i,t):d for i,t,d in a["geometry"]}
    gb={(i,t):d for i,t,d in b["geometry"]}
    for key in fa.keys()&fb.keys():
        check(ga[key]==gb[key],f"sample geometry changed {key}")
        check(all(fb[key].get(id)=="correct" for id,v in fa[key].items() if v=="correct"),
              f"lost correct ID {key}")
        for color in ("blank","unknown","wrong"):
            check(sum(v==color for v in fb[key].values())<=sum(v==color for v in fa[key].values()),
                  f"additional {color} {key}")
    if a["fixed"]:
        check(b["activation"]["verified"],"no exact pre-gesture source-only activation")
        check(b["activation"]["admission"]["StaleSpeculativeSkipped"]==0,"unexpected stale speculation")
        for cohort,ids in (("gen1",NEAR),("gen5",LATER)):
            x=[a["exact"][str(k)] for k in sorted(ids)]
            y=[b["exact"][str(k)] for k in sorted(ids)]
            complete=all(v["first"] in ("blank","correct") for v in x+y)
            old=sum(v["first"]=="blank" for v in x)
            new=sum(v["first"]=="blank" for v in y)
            cohorts[cohort]=dict(baseline_blank=old if complete else None,candidate_blank=new if complete else None)
            check(complete,"missing exact exposure "+cohort)
            check(new<old if cohort=="gen1" else new<=old,"no near improvement or shifted later blank "+cohort)
            for k,l,r in zip(sorted(ids),x,y):
                lc,rc=l["next_correct"],r["next_correct"]
                if lc is not None:
                    check(rc is not None and (rc["generation"],rc["phase"]=="Later")
                          <=(lc["generation"],lc["phase"]=="Later") and rc["ticks"]<=lc["ticks"],
                          f"later naturally correct raster {k}")
        aa,bb=a["fairness"],b["fairness"]
        check(aa["phase_timing_complete"] and bb["phase_timing_complete"],"missing phase bounds")
        at,bt=set(map(tuple,aa["targeted_pairs"])),set(map(tuple,bb["targeted_pairs"]))
        ao,bo=set(map(tuple,aa["overlap_pairs"])),set(map(tuple,bb["overlap_pairs"]))
        check(bt<at,"targeted phase-bound overlap not strictly reduced")
        check(bo.issubset(ao),"substituted other unrelated overlap")
        check(len(bb["unrelated_bg_before_gesture"])<=len(aa["unrelated_bg_before_gesture"]),
              "increased unrelated early background generation")
    for k in a["startup"]:
        check(b["startup"][k]<=a["startup"][k],"startup "+k)
    for k in ("lateness","interval_deviation","first_completion"):
        for stat in ("median","p95","max"):
            check(b["input"][k][stat]<=a["input"][k][stat],f"input {k} {stat}")
    check(set(b["input"]["first_late_steps"]).issubset(a["input"]["first_late_steps"]),"extra later deadline misses")
    for k in ("workers","queue_capacity","reserved","storage","quality","width","height"):
        check(a["native"][k]==b["native"][k],"policy changed "+k)
    for p in ("0","1","2"):
        aa,bb=a["native"]["priorities"][p],b["native"]["priorities"][p]
        for k in ("requests","unique_ids","generated","cancelled"):
            check(bb[k]<=aa[k],f"extra priority {p} {k}")
    aa,bb=a["native"]["priorities"]["1"],b["native"]["priorities"]["1"]
    for k in aa["queue"]:
        x,y=aa["queue"][k],bb["queue"][k]
        check(x is not None and y is not None and all(y[v]<=x[v] for v in ("median","p95","max")),
              "foreground queue "+k)
    for k in ("SourceOpens","SourceOpenCancellations","Generated","MetadataBytesHashed"):
        check(b["native"]["pipeline"][k]<=a["native"]["pipeline"][k],"native "+k)
    for k in ("EncodedBytes","EntryCount"):
        check(b["native"]["memory"][k]<=a["native"]["memory"][k],"encoded "+k)
    for k in ("DecodedBitmapBytes","DecodedBitmapEntries","PeakConcurrentBitmapDecodes"):
        check(b["decoded"][k]<=a["decoded"][k],"decoded "+k)
    for k in ("Foreground","Background","Interactive","Total"):
        check(b["sources"][k]<=a["sources"][k],"source "+k)
    check(b["cancellations"]<=a["cancellations"],"extra cancelled Viewer work")
    return dict(eligible=not failures,cohorts=cohorts,reasons=failures)


def pairs(records,order=ORDER):
    require(len(records)==len(order) and "".join(r["arm"] for r in records)==order,"wrong pair order")
    result=[]
    for i in range(0,len(records),2):
        a,b=records[i:i+2]
        if a["arm"]!="A":
            a,b=b,a
        if any(r["status"]!="validated" for r in (a,b)):
            result.append(dict(pair=i//2+1,eligible=False,reasons=["missing_or_invalid_arm"]))
        else:
            result.append(dict(pair=i//2+1,**compare(a["summary"],b["summary"])))
    return result
