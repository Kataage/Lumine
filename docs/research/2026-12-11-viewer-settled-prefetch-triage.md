# #634: two-row settled lookahead failure surfaced during #843

The [first Windows attempt on 7963eda](https://github.com/Kataage/Lumine/actions/runs/48642445595/job/149495397323)
stopped before packaging in `Enforce Viewer default two-row performance acceptance`.
At the 10k fixture, after a programmatic jump and the existing fixed
200ms dwell, the next three downward offset steps got no ready Bitmap
reuse. The last scheduled direction was -1 (upward), predecode started
at index 5124 and the visible end was 5158. It made seven predecodes,
then recorded 21 no-descriptor lookups and zero evicted-bitmap lookups.
The gate still requires both some forward reuse and at least eight
predecodes. The comparable [previous passing run](https://github.com/Kataage/Lumine/actions/runs/48636320858/job/149473543653)
had the same direction and indices, ten predecodes and three forward
warm hits. Both actual GitHub checkout revisions differ only by
documentation and ZIP inclusion.

On Linux headless with the matching Viewer benchmark and libvips,
run the unchanged 10k fixture with `--prefetch-rows 2` in eight
separate processes. Forward warm hits were `4,2,4,2,1,7,0,3` and
predecodes during dwell `11,9,11,9,8,18,7,10`. The zero-hit run matched
the Windows counters above, including no-descriptor count, direction
and indices. This is a reproduction of the automated failure signature,
not physical Windows/GPU acceptance or a proven cause.

The source code warms the chosen near row fully before the opposite
near row. That ordering is appropriate for real wheel intent, but the
dwell goes to a programmatic target and the next user direction is
unknown. The matching counters motivate testing a bounded, neutral
programmatic handoff against the original. Do not change the 200ms
dwell, narrow the fixture, increase background capacity or treat
a bitmap warmed in the wrong direction as pass.

The default two-row stage now optionally preserves only its synthetic
JSON files if its existing acceptance step fails. The artifact name
includes the CI attempt so a retry does not replace the failed sample.
The gate and normal successful upload path are unchanged.
