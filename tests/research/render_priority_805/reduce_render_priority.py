"""Conservative paired mechanism decision; never a product or release pass."""
import math
from statistics import median

TARGETS = set(range(25, 37))
ORDER = "ABBAAB"
FRAMES = ("Raw", "First", "Later")


def require(ok, message):
    if not ok:
        raise ValueError(message)


def quality(values):
    require(bool(values) and all(math.isfinite(v) and v >= 0 for v in values), "invalid timing sample")
    return dict(count=len(values), median=median(values), p95=sorted(values)[math.ceil(len(values)*.95)-1],
                max=max(values))


def colors(frame):
    if frame is None:
        return None
    return None if frame["ObservedToken"] != frame["ExpectedToken"] else {
        cell["ExpectedId"]: cell["State"] for cell in frame["Cells"]}


def summary(doc, arm, canonical_measure):
    canonical = canonical_measure(doc)
    require((doc["width"], doc["height"]) == (1200, 850), "wrong fixed viewport dimensions")
    require(doc["mode"] == "fixed" and doc["start_condition"] == "immediate"
            and doc["pre_burst"]["PollCount"] == 1 and doc["exact_tile_trace"] is None
            and doc["exact_cold_attempts"] is None and doc.get("exact_cold_draws") is None,
            "noncanonical or instrumented cold arm")
    require(doc["provider"]["MinimumBytes"] == doc["provider"]["MaximumBytes"] == 20_195_221,
            "different canonical marked PNG bytes")
    require(doc["drained"] is True and doc["InFlightThumbnailRequests"] == doc["ActiveBitmapDecodes"] == 0
            and not any(doc["provider"]["Queue"].values()), "not drained")
    require(doc["ThumbnailRequestsFailed"] == doc["TileLoadFailures"] == doc["provider"]["Pipeline"]["Failed"] == 0,
            "request/tile/native failures")
    require(canonical["settled_marker_fresh"] and canonical["settled"] == {"correct": 24},
            "not exact settled 24/24")
    lane = doc["render_priority_lane"]
    require(1 <= lane["Limit"] <= 2 and lane["Pending"] == 0, "lane cap or drain")
    require((lane["Granted"] == lane["PeakPending"] == 0) if arm == "A" else
            0 < lane["PeakPending"] <= min(lane["Granted"], lane["Limit"]), "lane not exercised or escaped cap")
    cache = doc["cache"]
    # Heavy route: default 2048 entries/1 GiB. Legacy small fixture:
    # 64 entries/32 MiB, enforced only by its original separate script.
    require(0 <= cache["DecodedBitmapEntries"] <= cache["DecodedBitmapEntryLimit"] == 2048
            and 0 <= cache["DecodedBitmapBytes"] <= cache["DecodedBitmapByteLimit"] == 1073741824
            and 0 <= cache["PeakConcurrentBitmapDecodes"] <= lane["Limit"], "decoded cache cap")
    provider = doc["provider"]
    require(0 <= provider["Memory"]["EncodedBytes"] <= provider["Memory"]["ByteLimit"] == 1073741824,
            "encoded memory cap")
    requests = provider["Requests"]
    require(all(row["Priority"] in (0, 1, 2) and row["Status"] in (-2, 0, 1)
                and 1 <= row["Id"] <= 96 for row in requests), "invalid request attribution")
    priorities = {}
    for p in (0, 1, 2):
        rows = [r for r in requests if r["Priority"] == p]
        phases = [r["Phases"] for r in rows if r["Phases"] is not None]
        generated = [r for r in rows if r["Status"] == 0]
        require(all(r["Phases"] is not None for r in generated), "generated source lost queue telemetry")
        priorities[str(p)] = dict(requests=len(rows), generated=len(generated),
                                  cancelled=sum(r["Status"] == -2 for r in rows),
                                  phase_samples=len(phases),
                                  queue={key: quality([ph[key] for ph in phases]) if phases else None
                                         for key in ("QueueAdmissionMilliseconds", "WorkerQueueMilliseconds")})
    require(priorities["1"]["phase_samples"] > 0, "foreground queue not measured")
    require(doc["provider"]["Frequency"] == doc["TickFrequency"] > 0, "incompatible monotonic clock")
    all_rows, target_rows, geometry, stale, late = [], {}, [], [], []
    seen = set()
    steps = doc["steps"]
    for s in steps:
        for name in FRAMES:
            frame = s[name]
            if frame is not None:
                require(s["InputTicks"] <= frame["RenderStartTicks"] <= frame["BeforeReadTicks"] <= frame["AfterReadTicks"],
                        "render timestamp order")
            content = colors(frame)
            if content is None:
                stale.append([s["Generation"], name, "missing" if frame is None else "stale"])
            else:
                require(all(v != "wrong" for v in content.values()), "wrong asset raster")
                all_rows.append([s["Generation"], name, content])
                geometry.append([s["Generation"], name,
                                 [[c["ExpectedId"], c["X"], c["Y"]] for c in frame["Cells"]]])
        first = colors(s["First"])
        target_ids = set(s["NeverVisibleIds"]) & TARGETS
        require(not (seen & target_ids) and (not target_ids or s["Direction"] == 1), "ambiguous first exposure")
        seen |= target_ids
        for asset in sorted(target_ids):
            # Stale is retained, never scored as blank or successful.
            target_rows[str(asset)] = dict(generation=s["Generation"],
                                          first=first[asset] if first is not None else "stale")
        if s["FirstDoneMs"] > s["LaterTargetMs"]:
            late.append(s["Generation"])
    require(seen == TARGETS and len(target_rows) == 12, "wrong exact cohort")
    intervals = [b["InputMs"] - a["InputMs"] for a, b in zip(steps, steps[1:])]
    return dict(canonical=canonical, exact_first=target_rows, lane=lane, frames=all_rows,
                geometry=geometry, missing=stale,
                input=dict(lateness=quality([s["LatenessMs"] for s in steps]),
                           interval_deviation=quality([abs(v-50) for v in intervals]),
                           first_after_later_target=len(late), first_late_steps=late,
                           first_completion=quality([s["FirstDoneMs"]-s["TargetMs"] for s in steps]),
                           lateness_per_step=[s["LatenessMs"] for s in steps],
                           intervals=intervals, first_done_from_target=[s["FirstDoneMs"]-s["TargetMs"] for s in steps]),
                native=dict(priorities=priorities, workers=provider["WorkerCount"],
                            queue_capacity=provider["QueueCapacity"], reserved=provider["ReservedInteractiveWorkers"],
                            storage=provider["StorageMode"], quality=provider["Quality"], width=provider["MaxWidth"],
                            height=provider["MaxHeight"], pipeline=provider["Pipeline"], memory=provider["Memory"]),
                decoded=cache, sources=doc["sources"], cancellations=doc["ThumbnailRequestsCancelled"])


def compare(a, b):
    failures = []

    def check(ok, name):
        if not ok:
            failures.append(name)

    x, y = a["exact_first"], b["exact_first"]
    both = list(x.values()) + list(y.values())
    complete = all(v["first"] in ("blank", "correct") for v in both)
    check(complete and [x[k]["generation"] for k in sorted(x)] == [y[k]["generation"] for k in sorted(y)],
          "exact_first_coverage_or_geometry")
    before = sum(v["first"] == "blank" for v in x.values())
    after = sum(v["first"] == "blank" for v in y.values())
    check(after < before, "no_strict_exact_blank_improvement")
    check(all(y[k]["first"] == "correct" for k in x if x[k]["first"] == "correct"),
          "lost_exact_correct_identity")
    # Compare missing positions, not just totals.
    missing_a = {(step, kind) for step,kind,_ in a["missing"]}
    missing_b = {(step, kind) for step,kind,_ in b["missing"]}
    check(missing_b.issubset(missing_a), "additional_missing_or_stale_frame")
    fa = {(i,t):d for i,t,d in a["frames"]}
    fb = {(i,t):d for i,t,d in b["frames"]}
    check(all(set(fa[k]) == set(fb[k]) for k in fa.keys() & fb.keys()), "visible_id_geometry")
    ga = {(i,t):d for i,t,d in a["geometry"]}
    gb = {(i,t):d for i,t,d in b["geometry"]}
    check(all(ga[k] == gb[k] for k in ga.keys() & gb.keys()), "sample_coordinate_geometry")
    stats_a, stats_b = a["canonical"]["stats"], b["canonical"]["stats"]
    for metric in ("blank", "unknown", "wrong"):
        keys = [f"First/{sign}/all/{metric}" for sign in ("forward", "reverse")]
        check(sum(stats_b.get(k,0) for k in keys) <= sum(stats_a.get(k,0) for k in keys),
              f"additional_first_{metric}_outside_or_inside_primary_targets")
    for frame in ("Raw", "Later"):
        keys = [f"{frame}/{sign}/all/unknown" for sign in ("forward","reverse")]
        check(sum(stats_b.get(k,0) for k in keys) <= sum(stats_a.get(k,0) for k in keys),
              f"additional_{frame}_ambiguous_identity")
    for metric in ("lateness", "interval_deviation", "first_completion"):
        for statistic in ("median", "p95", "max"):
            check(b["input"][metric][statistic] <= a["input"][metric][statistic],
                  f"{metric}_{statistic}_regression")
    check(set(b["input"]["first_late_steps"]).issubset(a["input"]["first_late_steps"]),
          "additional_first_past_later_target")
    for key in ("workers", "queue_capacity", "reserved", "storage", "quality", "width", "height"):
        check(a["native"][key] == b["native"][key], f"native_policy_{key}_changed")
    for p in ("0", "1", "2"):
        na, nb = a["native"]["priorities"][p], b["native"]["priorities"][p]
        for k in ("requests", "cancelled", "generated"):
            check(nb[k] <= na[k], f"extra_p{p}_{k}")
    # Foreground remains independent of background, never pooled.
    na, nb = a["native"]["priorities"]["1"], b["native"]["priorities"]["1"]
    for key in ("QueueAdmissionMilliseconds", "WorkerQueueMilliseconds"):
        qa, qb = na["queue"][key], nb["queue"][key]
        check(qa is not None and qb is not None and all(qb[k] <= qa[k] for k in ("median", "p95", "max")),
              f"foreground_{key}_regression_or_missing")
    for k in ("SourceOpens", "SourceOpenCancellations", "Generated", "MetadataBytesHashed"):
        check(b["native"]["pipeline"][k] <= a["native"]["pipeline"][k], f"native_{k}_regression")
    for k in ("EncodedBytes", "EntryCount"):
        check(b["native"]["memory"][k] <= a["native"]["memory"][k], f"encoded_{k}_regression")
    for k in ("DecodedBitmapBytes", "DecodedBitmapEntries", "PeakConcurrentBitmapDecodes"):
        check(b["decoded"][k] <= a["decoded"][k], f"decoded_{k}_regression")
    for k in ("DecodedBitmapEntryLimit", "DecodedBitmapByteLimit"):
        check(a["decoded"][k] == b["decoded"][k], f"changed_{k}")
    check(a["lane"]["Limit"] == b["lane"]["Limit"], "changed_decoder_cap")
    for k in ("Foreground", "Background", "Interactive", "Total"):
        check(b["sources"][k] <= a["sources"][k], f"source_{k}_regression")
    check(b["cancellations"] <= a["cancellations"], "additional_viewer_cancellation")
    return dict(eligible=not failures, baseline_blanks=before if complete else None,
                candidate_blanks=after if complete else None, reasons=failures)


def pairs(records):
    require(len(records) == len(ORDER) and "".join(r["arm"] for r in records) == ORDER,
            "wrong experimental ordering")
    result = []
    for i in range(0, len(records), 2):
        x,y = records[i:i+2]
        a,b = (x,y) if x["arm"] == "A" else (y,x)
        if any(r["status"] != "validated" for r in (a,b)):
            result.append(dict(pair=i//2+1,eligible=False,reasons=["missing_or_invalid_arm"]))
        else:
            result.append(dict(pair=i//2+1,**compare(a["summary"],b["summary"])))
    return result
