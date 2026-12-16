# Live-density diagnostic (not acceptance)

This experiment is separate from Lumine #844 and does not ship a binary.
Both arms use an identical headless overlay and the real GridSmall thumbnail
pipeline against the same temporary generated fixtures:

- A: verified baseline at 7963eda2.
- B: the unpromoted capped late-readiness retry at fd62553c.

Each scenario (fixed/switch, immediate/200 ms, and a pre-warmed switch) runs
in a fresh process. A/A exposes baseline-to-baseline differences on the
same runner; A/B and B/A balance simple ordering effects. This quantifies
one small sample, not a significance or user-hardware claim. Files may be
in the OS cache. Compare exact expected IDs, first rendered frame, settle
and reuse. A passing process exit does not turn genuine blank or wrong
tiles into success: they are reported observations for the research
result. Malformed evidence and an unexercised viewport fail the harness.

Underlying Viewer assemblies are pinned, and the existing 1500 ms,
10-second settle, ordinary scroll and memory limits are not edited.
No app binary, source PNG or image raster is published by this workflow.
The previous 7/7 vs. 5/7 failure remains in run 49533406559.
