# Explicit transformed-hypothesis ordering (#843), 2026-12-25

Keep the normal geometry search by existing distance and all ordinary and exact searches unchanged.
The explicit alternate order gives candidates whose *existing best* hypothesis is nonzero
(rotation/mirror or 75% query-side crop) precedence, retaining the old key within each group.
It neither changes radius eligibility nor picks a different best hypothesis, and reports the same
distinct total. If more than the bounded result limit qualifies, the shown subset can change.
Shift/translation is not one of these 17 query hypotheses. The command is not automatic
identity, similarity threshold, provenance, derivation or source-direction classification.

In three separate authored optical experiments (Anna public-domain, DoubleFree CC0 and XCVG
project art, sources recorded in isolated diagnostics), fixed radius policy and complete prior
candidate lists were unchanged. Stable nonzero-first presentation increased mirror/rotation/crop
hits at top5 from 5/35 to 35/35, and all labeled geometric controls from 5/49 to 35/49.
Original distance mode is retained because ordinary and exact candidates can move down; two
source-named reversed variants were also promoted. These are mechanical transforms and
source-name labels, not semantic ground truth or final holdout. Neither radii nor candidate
adoption were tuned. Adding matched-both preference did not improve these results.

NativeAOT isolated Core run 51738924234 verified exact legacy/default/full-sort parity at
4k, 10k, 100k and 400k, uniform and clustered rows; caps 1, 64 and 256, single metric
settings and guards. All 8 cases passed. At 400k cluster, 267,689 distinct candidates,
250,574 best transformed; three old/default/preferred median scan times 25.037/23.804/23.797
ms and 6,848 managed-byte allocation per measured call, excluding source decoding and DB.
No claim about physical Windows UI performance or real image corpus size.
The opt-in key adds Scale+1 to the original hypothesis presentation rank, leaving stored
evidence and the original default rank intact; no extra heap, schema, source reads or writes.
Mounted and NativeAOT product regression must pass prior to delivering a review candidate.
