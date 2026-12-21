# Synthetic overlay vs meaningful local edit (#843, diagnostic only)

Separate from the frozen CC0 calibration and holdout. The generator has no
external assets or dependency and creates 32 RGB PNGs and 28 labeled comparisons
in a new directory. All inputs and the oracle are byte-pinned. Each changed
variant has 396 changed pixels and the same 70x14 bounding box; glyph and brow
edits use matched absolute RGB changes of 12 and 56. These are deliberately
synthetic graphic controls, not a representative illustration corpus.

The standalone Windows NativeAOT program uses frozen product extraction,
exact-byte verification, visual/local metrics and Core near ranking with
the unchanged diagnostic radii (8/8/24, limit 64). Opaque filenames and a
fixed hashed asset-ID permutation keep labels out of the inputs. Labels
are used only to audit the numeric outputs. A missing near candidate is
not a nonmatch, and a meaningful edit being similar is not itself a
false grouping. Geometry retrieval and complete app/catalog workflows are
not measured here. A matched near rank never declares exact identity.

No changes to the frozen product pilot, its oracle, the final evaluation,
product thresholds, similarity defaults, or review distribution. The
workflow retains numerical evidence only, never original/derived images.
