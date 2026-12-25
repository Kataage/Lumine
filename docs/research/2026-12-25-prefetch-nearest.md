# #805: nearest decoded row after a missed initial admission (2026-12-25)

**Scope:** candidate review only. No physical-Windows approval, release, or
change to #634/#397/#819. The earlier review build is retained unchanged.

## Failure and correction

The five-second lookahead cancellation scope already gives foreground requests
priority. The initial decoded lookahead uses a finite readiness poll of
80 × 25 ms. If this poll never admits the bitmap plan, the later idle phase
previously began at the planned number of rows, not the number of rows attempted:
it could skip the nearest unprepared row.

When initial admission misses, allow one bounded adjacent-row recovery after
the near source tasks settle and before distant source work. This uses the
existing readiness predicate, at most 12 × 25 ms rechecks, and the original
viewport token. It does not add a worker, a cancellation lifetime, a cache
budget, a new source generation policy or a new boundary walk; opt-in one-row
and the outward-clamped fallback remain unchanged. The subsequent idle cursor
starts at zero if none of the original plan was attempted, or one if the bounded
adjacent recovery was attempted. If initial admission succeeded, the existing
cursor and flow are unchanged.

## Evidence (Windows hosted, synthetic only)

- [Run 51716859133](https://github.com/Kataage/Lumine/actions/runs/51716859133):
  mounted 1-pixel gated fixture, both original late trials had 0/6 near
  presentations and exact neighbor reuse false; cursor correction had 6/6
  and exact reuse true. Normal, movement and detach were checked; all tracked
  operations drained at the unchanged 10-second idle check.
- [Run 51718578205](https://github.com/Kataage/Lumine/actions/runs/51718578205):
  96 distinct marked 2400×2800 RGB PNGs, 20,195,221 bytes each; actual
  libvips Q80/256 MemoryOnly processing, two workers and libvips concurrency
  two on four logical CPUs. OS cache was not evicted. In the forced-late dense
  layout, original 0/9 vs cursor correction 9/9, exact next-asset logical
  readiness 51.24/55.36 ms vs 22.06/22.82 ms. Fixed geometry remained 0/6;
  no idle bitmap attempts and source work consumed the bounded lifetime.
- [Run 51719739260](https://github.com/Kataage/Lumine/actions/runs/51719739260):
  same 96-source/density/worker method, ABBA comparison of cursor-only B and
  nearest-before-far C, twelve fresh processes and five light mounted
  controls. Both B and C had all nearest descriptors in both geometries at
  the eventual 10-second check (6/6 or 9/9 and exact reuse); on this faster
  runner the previous fixed miss did not reproduce. C's four late trials each
  attempted the early adjacent row once; all four normal controls zero early
  attempts. The last nearest encoded-cache retrieval (relative to the
  provider's origin) preceded the first far original generation in C:
  fixed B 5151.5–5314.7 ms vs C 3164.1–3189.2 ms; dense B 4405.8–4422.9 ms
  vs C 3217.6–3219.8 ms. The production control flow awaits the decoded-row
  preparation before scheduling distant sources. Scroll-ready times after
  the idle check were comparable between B and C, not a speedup claim.
  All twelve cases preserved geometry, exact reuse and idle queue/decoder
  zero; fixture digest verified after the comparison. Five light controls
  passed, including move/detach without old neighbor warmth.

The heavy source image content is synthetic solid colors and these are hosted
headless control measurements, not a user's typical illustrations, physical
display timing or a product release decision. Actual cold/warm and rapid
wheel/density/reversal behavior still require all original strict gates,
a focused mounted regression, and owner observation. Keep the original
failing observations rather than accepting a favorable rerun.
