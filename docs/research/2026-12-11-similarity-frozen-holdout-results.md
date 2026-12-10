# #843: Frozen Windows illustration holdout (v2)

The [Windows NativeAOT holdout job](https://github.com/Kataage/Lumine/actions/runs/48636320858/job/149473543142)
ran the previously calibrated executable unchanged against 48 new images
from disjoint publishers. This is exploratory validation, not a release,
threshold selection or product-owner acceptance. The newer PR executable
was not substituted.

- Holdout [aggregate artifact](https://github.com/Kataage/Lumine/actions/runs/48636320858/artifacts/16449773694),
  ZIP SHA-256 `bf831066a73c1dcb1adb6d1ea2dfedf94397363212feb02e58e009655e498da2`.
- Frozen product executable SHA-256 `430ed7fb8d1b1100ef4ff790dd1201bb4065138cb5f3c87b106c4cbad93e769e`,
  from calibration run `48609112160`, product artifact `16436986999`.
- Oracle SHA-256 `1aad99a21cf242fa116fe44eed1188dbc22236fa6e8949afb0336602feb6a69c`;
  policy SHA-256 `131f34555f6db6ce595b085acd79286a32e8076c75e64fbc065dce6cdd185273`.
- Recomputed all aggregate scores from the downloaded result and frozen
  oracle; no score changed. All 48 inputs ready, 6 queries completed.
  All 48 labeled exact judgments correct (6 identical, 42 different,
  no unknown); this is not a population error rate.

| Mode | Top 1 known hits | Top 5 known hits | Top 10 known hits | Unjudged slots at top 5 / 10 |
| --- | ---: | ---: | ---: | ---: |
| Near (exact, lossless re-encode, rendition) | 6/24 | 20/24 | 24/24 | 6 / 17 |
| Geometry (crop, rotation, mirror) | 0/18 | 8/18 | 17/18 | 5 / 10 |

These are counts on an incomplete pair oracle, not overall precision.
Byte-identical items are ranked first in both modes; they are not part
of the geometry-only numerator above. Unjudged slots are neither true
nor false positives. An annotated meaningful edit appeared at rank 3 in
both modes, but exact comparison classified it as different. Two other
annotated meaningful edits ranked 11 in near, 21 in geometry; the fourth
did not appear. The two annotated different-subject negatives did not
appear. Do not claim this small split excludes near lookalikes.

Crops ranked 9/11/6/7/6/6 (all six found, one outside top 10); mirror
and rotate each reached the top 10 in all six queries. Searching only
a deeper list would add review work, not fix the ranking. Keep exact
separate from candidates and do not pick a radius, alter a ranking, or
change the UI thresholds using this held-out split.

For a separate, predeclared study, add new licensed pairs of actual
eye/hand/text/clothing edits, stable JPEG/rendition controls and varied
crops. Freeze calibration and a fresh disjoint evaluation before testing
any local-difference ranking feature. Evaluate hard-negative exposure
as well as crop rank alongside ordinary near recall. Physical Windows
scrolling, display density, narrow Japanese UI and reversible relations
remain separate acceptance work; CI is not a substitute.

The first holdout attempt on `7577075` failed after computation before
writing evidence because the clean checkout lacked an artifacts parent.
Commit `fc77fbd` permits creating missing parents, without replacing
existing evidence or altering the frozen classifier. Retain the original
failure in the run history; do not infer its metrics from the retry.
