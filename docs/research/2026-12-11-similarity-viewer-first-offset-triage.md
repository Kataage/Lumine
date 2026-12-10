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

## Routed wheel sequence and density controls

On the Linux headless 10k synthetic fixture, run the existing 10-event
routed probe for each of Grid/List at fixed density 0, 1 and 2, three
fresh processes per condition. Every 50px event changed the Skia frame
within one render pass. That is a frame-motion observation; it does not
show that every visible tile was ready.

| Layout | Fixed density | Peak visible tiles not ready at first raster |
| --- | --- | --- |
| Grid | 0 | 9 in each of 3 runs |
| Grid | 1 or 2 | 0 in all 6 runs |
| List | 0, 1 or 2 | 1 in all 9 runs |

Repeat Grid 0 with `--prefetch-rows 0/2/3`, three times for each
setting. Peak not-ready stayed at 9 every time. Additional thumbnail
source requests during the burst were 34 with 0 rows, 142 with 1 row,
and 204–205 with 2–3 rows. Increasing the radius alone did not improve
this case; it is not a basis to change the product's prefetch settings.

To repeat, build the Viewer benchmark and run
`dotnet run --project tools/Lumine.Viewer.Benchmarks -c Release --no-build -- --count 10000 --prefetch-rows 1 --wheel-sequence-layout grid --wheel-sequence-density 0 --wheel-sequence-evidence-dir <new-frames> --output <new-json>`.
Change the layout, density or prefetch argument per run and use fresh
output paths. The probe holds density fixed and starts after a 200ms
warm-up; it does not measure switching density, physical input-to-present
or first startup. Do not count UI not-ready as sampled dark pixels.

At `7577075`, a later Windows Core run measured 5 blue/2 dark/0 other in
the first-offset raster and passed its unchanged gate. Neither this
result nor the Linux sequence closes #634 or establishes a physical
Windows fix.
