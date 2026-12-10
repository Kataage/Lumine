# #843/#634: retaining the first-offset Skia failure

[Windows Core first attempt](https://github.com/Kataage/Lumine/actions/runs/48621986134/job/149422441388)
on PR head `6c66e419a2a6454efa4a6085a2074f3b8fcbbab3` stopped
at "Verify actual Skia raster placeholder accounting": the seven sample
points at y710 of the newly exposed row measured **0 blue, 7 dark, 0
other**. The previous [background-only revision's run](https://github.com/Kataage/Lumine/actions/runs/48615742269/job/149400002733)
at the same sampling line measured **3 blue, 4 dark, 0 other**. It
cleared the existing gate, but those four observed placeholders are not
evidence that a physical user will see a blank-free grid.

The current revision differs from the previous one in the similarity
repository query, isolated query tool and its research notes. The
standalone headless benchmark uses its fixture asset/thumbnail provider
for this raster and never calls the changed similarity repository method.
The two Windows captures alone cannot attribute the different result to
the SQL change or establish that it is environmental noise. Keep the
original failure recorded and rerun only at the same SHA.

## Reading the two frames

The opt-in frame diagnostic now also records before-capture viewport
readiness and the actual scroll intent and makes a **separate control
image at the same offset** after the existing readiness wait. It does not
substitute the control for the early raster or add a wait before capturing
the first frame. A dark early row that turns blue in the control is a
transient readiness or scheduling observation, not a false classifier by
default. A dark control with ready UI state warrants checking sample
position and paint/compositor synchronization independently. Read both
with the sampled coordinates and wait/warm diagnostics, not just the
color summary.

Retain the opt-in PNGs and JSON when the capture succeeds even if the
unchanged audit fails; in the original run no frame artifact survived
that later failure. The actual gate, timing benchmarks and resource
bounds are unchanged. These are synthetic Skia frames, not a physical
Windows GPU present or the owner's density/scroll acceptance.

## Linux diagnostic cross-check

Using exact previous and current source archives, the same 10k synthetic
input and the matching libvips version, compare six alternating runs.
First-offset **blue samples** were `7, 2, 7, 7, 2, 7` on the previous
revision and `4, 7, 7, 7, 7, 2` on the current revision. Both expose
transient blank samples under this probe; these small Linux samples
neither reproduced the exact Windows 0/7 result nor prove platform
parity. This comparison was on the cloud computer without a physical
GPU display or an owner library.

The instrumented current build captured six first-frame/control pairs;
the first blue counts were `2, 7, 7, 7, 7, 7`, and all six later
same-offset controls measured 7/7 blue. The first 2/7 case had five
visible tiles not ready before painting; another pre-capture UI
observation registered three unready but the actual first raster was
already blue in all seven sampled spots. UI counters and painted pixels
cannot replace each other. The opt-out run produced no control and the
existing ten strict Skia A/B fixture checks still passed, including
explicitly rejecting the historical 0-blue/7-dark result.
