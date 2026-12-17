# Startup idle prefetch diagnostic (#805)

The Windows workflow uses the frozen #844 Viewer code, with its original resource
limits and existing acceptance gates. The benchmark overlay does not change the
Viewer or substitute its thumbnail pipeline. New processes alternate default
lookahead with an explicitly disabled lookahead control. Both use the exact same
synthetic heavy PNG fixture; the OS cache is not flushed. Fixture contents are
verified after all runs.

These are different observations:

- **Source work:** pipeline operations or completed lookahead source batches are
  not proof that a decoded bitmap is still available.
- **Preparation:** only an exact descriptor plus a matching resident bitmap
  before input demonstrates reuse readiness via lookahead. A realized overscan
  tile can already be ready in the disabled control; separate that from actual
  lookahead activity.
- **Presentation:** compare the immediate post-input raster and a later generation-marked raster with the expected image IDs. A ready indicator is not proof of paint. A headless
  raster does not establish actual Windows GPU presentation.
- **Idle extension:** the 300 ms delay starts when the bounded source lookahead
  batch has completed, and applies to extra idle rows only; normal adjacent
  lookahead can begin earlier. The 5 s cancellation deadline and 10 s idle drain
  checks represent different boundaries.

This protocol investigates no-input startup; it does not replace the 1500 ms
far-seek gate, 10 s idle drain, strict first-raster checks, or owner acceptance.
The earlier red Windows observations remain in the record. No persistent cache,
original owner files, or published distribution artifact is involved.
