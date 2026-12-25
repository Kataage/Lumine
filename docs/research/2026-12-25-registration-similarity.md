# Explicit selected-pair translation evidence (#843), 2026-12-25

The candidate is deliberately not a classifier or a search re-ranking policy. The existing
search descriptors, stored vectors, exact byte verifier and relation writes are unchanged.
Only an explicit selected-pair comparison requests the normalized RGBA raster under the
same source guards. Each input is capped at 8,000,000 pixels (32 MB RGBA); default
extraction does not capture it, and unavailable registration preserves ordinary comparison.
Both sources are verified against the displayed catalog revisions before publication.
The session retains only numeric evidence and its existing preview, not the raw raster.
The original images and preview stay unmodified.

The coarse/fine sampled, bounded translation search evaluates same-size canvases only;
the displacement applies to the right raster, at most 24 px each axis and at least 95% area
overlap. Final residual is measured over actual overlapping pixels. The clipped white/black/
alpha objective and the displayed white-background local residual are different metrics.
Boundary and equal local objective warnings are not guarantees of uniqueness, and a low
residual is not identity or derivation evidence. Zero-total-opacity input has zero omitted
opacity, not a fabricated 100% loss. No semantic classification or automatic shift is applied.

Evidence (diagnostic only): Windows NativeAOT run 51729962004 matched 89/89 pinned author
and synthetic control observations; normal extraction parity 104/104 and legacy six
launches passed. Two 21.12 MB RGBA/21.124 MB encoded synthetic images yielded -8 px
with 99.667% overlap and zero residual; 743.8 ms comparison alone, 785.0 ms four guarded
extractions together. This is not the UI latency or a physical-device acceptance.
The first run 51728930994 stopped before the component probe because the licensed fixture
4M pixel limit rejected the larger synthetic control; only the fixed synthetic fixture builder
was corrected. Neither the input budget nor the acceptance assertions were weakened.
The new UI integration adds a zero-opacity guard regression and remains a review candidate
until all applicable product and physical acceptance gates pass. No source images are shared.
