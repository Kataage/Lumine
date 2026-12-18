# Matched startup residency diagnostic (#805)

Frozen Viewer: `7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc`.
Use fresh processes and the same synthetic 96-image, ~20 MB PNG corpus. Both
conditions use fixed Grid 1 and the same 28-wheel forward/reverse route.
Immediate means after the initial logical viewport is ready, not after a zero
wall-clock wait from app launch. Resident waits for exact IDs 31–36 before
input; this bounded wait is a test condition, not a proposed product delay.
A resident timeout is an inconclusive treatment, not a successful cold result.
The earlier density-switch condition had previously seen those IDs, so is
not a substitute for this comparison.

Compare only runs with an exact pre-input cache identity witness and a
future exposure of those IDs. Distinguish not resident, resident but not
reused, and updated binding not painted in the matching raster generation.
Record raw, first generation-confirmed, and (if obtained) later frames
separately. A missing later sample is not an image success. Residency compares
an untouched snapshot; it never triggers an Acquire or promotes an entry.
Waiting for residency also warms other work; do not infer exact causality
from the two process means alone. Compare per asset and inspect deadlines.
A bitmap being ready after capture doesn't prove anything about the moment
of rendering.

These observations do not replace physical Windows review, the frozen
release gates, the 1500 ms far-seek requirement, or the prior red runs.
Apps, production acceptance files and the shared distribution are unchanged.

The workflow runs separate plain and opt-in traced processes. Only the trace
checkout receives the temporary Viewer patch, and both conditions there receive
the same hooks. Keep the plain run as the timing reference; instrumented
observations are for stage attribution and do not establish physical GPU
presentation. A timestamped assignment before a requested render tick does
not prove that the sampled tile consumed it on the compositor thread.
