# Cold Grid 1 exact tile stage diagnostic

Pinned frozen Viewer: `7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc`.
Apply the existing matched-residency canonical benchmark overlay from
`diagnostic/805-matched-residency` first. Use the same immutable 96 PNG
fixture as the canonical wave; originals are synthetic and approximately
20 MB each. No photographs, file path, source bytes, screenshot, app ZIP,
threshold change, or release verdict belongs in an output artifact.

- **Plain arm:** keep the pinned Viewer unchanged. Use either the canonical
  overlay or also apply `cold-wave-harness.patch` (then leave its new flag
  off). Sets of blank/correct exact IDs alone are observational; do not infer
  stages from the plain arm.
- **Traced arm:** apply the standalone v2 exact Viewer attempt/geometry
  patch from the paired Viewer agent on frozen product code and
  `cold-wave-harness.patch` on the canonical overlay. Do not apply the older
  residency/Image.Source trace simultaneously. Build Release as usual.

Use a fresh process and a unique output file for each arm:

    dotnet <benchmark.dll> --burst-density-root <fixture> --burst-density-mode fixed --burst-density-start immediate --burst-density-cold-stage 0 --output plain.json
    dotnet <benchmark.dll> --burst-density-root <fixture> --burst-density-mode fixed --burst-density-start immediate --burst-density-cold-stage 1 --output traced.json
    python reduce_cold_wave.py traced.json

The harness does not insert a new preparatory wait, barrier, wheel gesture,
dispatch or rendering pass. It leaves canonical due times (50 ms wave,
25 ms later target), initial calibration, skip semantics, first markers and
10-second drain unchanged. On the traced arm an opt-in read-only mounted
geometry snapshot brackets each ordinary render/read for target IDs 25–36,
including actual pending and assigned attempt IDs. It is strictly a
stage witness: observation itself perturbs timing; never compare it to plain
as performance A/B. Linux only uses a configured font family and the
project's pinned SDK/native libs; a fresh desktop/OS file cache is not
guaranteed.

The reducer requires a current compositor marker, exact sampled asset/color
and axis anchor, exact mounted geometry and its viewport clip, and a
trace matching immutable asset ID and revision + current attempt, session
and layout. It separates not mounted, not ready in layout, source pending,
decoded lease pending, assignment pending, assignment/layer mismatch and
confirmed exact source assignment before a blank raster. The last case
does not establish a physical Windows presentation or GPU failure.
A missed later sample is recorded as such, not silently replaced by a
favorable capture. The separately labelled next natural correct raster
may be at the next notch; if its attempt is different, it doesn't prove
delivery by the earlier attempt. Controlled barriers are not passed by this
harness. Pending writes/dropped events invalidate a traced run.

Recommended stage decision: focus on the earliest proven pending stage
which is consistently associated with the blanks; do not change cache
budgets merely because an overlay marker is fresh. If assignment and
geometry already match before a blank then specifically investigate
gallery composition/layer handoff under a separate causal control.
