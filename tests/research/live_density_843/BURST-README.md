# Isolated Grid 0→1 wheel-burst diagnostic

Copy only `tools/Lumine.Viewer.Benchmarks/BurstDensityProbe.cs` into the
existing live-density diagnostic checkout, together with the small
`Program.cs` dispatcher branch for `--burst-density-root`. Keep that
checkout's existing `HeavyProvider.cs`, `BenchmarkApplication`, and
version-pinned product source. No release code or existing scenario
thresholds change. `summarize_burst.py` is an optional separate reducer.

Prepare the immutable fixture once using the existing command:

    dotnet <benchmark.dll> --live-density-root <fixture> --live-density-prepare-only 1

Use the same fixture for sequential arms and keep the others idle. Each
invocation creates a fresh bound viewer and MemoryOnly product pipeline;
neither the OS file cache nor external display hardware is controlled.
Use a new output path each run.

    dotnet <benchmark.dll> --burst-density-root <fixture> --burst-density-mode fixed --output fixed.json
    dotnet <benchmark.dll> --burst-density-root <fixture> --burst-density-mode switch --output switch.json
    python summarize_burst.py fixed.json switch.json

If adding repetitions, reverse the order for the second pair and retain
all samples. One optional `--live-density-verify-only 1` after all arms
checks hashes. Do not run fixture creation or hash verification in the
timed section. The 96 images are solid synthetic 20MB PNGs with unique
colors, not user content or a high-entropy corpus.

- The fixed arm starts Grid 1; the switch arm transitions Grid 0→1 after
  initial viewport ready, runs one layout/render checkpoint, then starts
  immediately without a post-rebind readiness wait. The first two full
  startup rows calibrate image IDs. Blanks outside those rows remain in the
  initial record rather than becoming reasons to wait or retry.
- 28 individual public routed wheel events on 50ms absolute deadlines:
  8 forward, 8 backward, 6 forward, 6 backward. Observe real event count,
  intent and ~50px offset per notch. No `WaitForReady` occurs between notches.
  Actual input timestamps and lateness are evidence, not hidden waits.
- Raw raster: one explicit timer tick without draining the dispatcher.
  First post-dispatch raster: exactly one dispatcher/render pair. Later:
  one independent, generation-marked snapshot planned at +25ms, skipped
  if too near the next input deadline. There is no loop waiting for a
  fresh frame. Each image-bearing record verifies its unique marker and
  samples exact RGB-to-ID correspondence independently of logical bitmap
  readiness; stale frames do not constitute proof of missing pixels.
- `ExpectedIds` = all meaningful visible image boxes (≥24 px intersection);
  `NewIds` = geometry delta since the previous notch. `NeverVisibleIds` =
  not previously visible, including pre-switch Grid 0. Reverse exposures
  can be previously visible/cache-warm. `FirstReadiness`/`LaterReadiness`
  are logical timing witnesses, distinct from the actual raster.
- Mutually exclusive raster outcomes: correct / wrong (another exact
  fixture ID) / blank (measured analytical placeholder color) / unknown
  (if color fits no ID or is ambiguous). An analytical ramp handles the
  gradient on the right side of the caption to observe reverse exposures.
- `drain_ms` is relative to last routed event: must be at least 10,000ms.
  `drained` means attached viewer request/bitmap decode counts and all
  native pipeline worker/queue counters are zero before teardown. Settled
  exact-ID screenshot evidence is separate and tagged with a distinct token.
- Structural invalidity raises or makes the reducer fail; startup ready,
  wheel delivery, known geometry, generation attribution and drain
  timestamp are structural checks. Skipped/stale frames, raster misses,
  dirty drain, and source/tile failures are reported as evidence, not
  rescued or silently converted to passes. The raw JSON is the authoritative
  artifact. The compact reducer reports data but does not set release timing
  or blank-thumbnail thresholds. Hosted Skia headless isn't a physical
  Windows GPU-present fence; do not infer physical frame pacing or speedups.
