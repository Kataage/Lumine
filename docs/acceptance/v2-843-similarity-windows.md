# Lumine v2 #843: Windows acceptance extension

Run once alongside the existing #634/#819 Windows acceptance pass, on a packaged
Windows build that includes the batch and relation UI. Do not mark this accepted
from compilation, synthetic CI, or a previous build. Record package SHA, Windows
version, display scale, window size, image count and whether the run is cold or
warm. Keep user images, filenames and screen captures containing private data
local; report times, outcomes and redacted evidence.

## Non-destructive review

- Use a disposable catalog with byte copies, resized/re-encoded copies, a crop
  or rotation, and hard negatives where only eyes, hands, text or colors differ.
  Record candidate order, coverage, false matches and misses at the tested radii.
  A similarity score is not identity or evidence of derivation direction.
- Check the Japanese UI by mouse and keyboard at normal and narrow widths.
  Verify that selecting a candidate or showing byte evidence alone does not
  enable relation creation. Open the visual comparison, then change candidate,
  rerun a search, or recheck results: the old form must no longer save.
- In a reviewed pair, open the form and attempt save with each required field
  unset. Explicitly select the reverse direction and a type, save, and check the
  database-backed Lineage view for the selected parent/child and type. Retry the
  same relation and verify it is not overwritten. Record source SHA-256 and
  modification timestamps before and after, including after undo.
- Leave a different pre-existing relation on the same pair. Undo the newly
  created relation after closing/reopening the search dialog, and verify only
  its row is removed. Open the dialog from another library before reopening:
  the first library's undo must not appear there.
  For a stale-source case, change a disposable fixture after comparison, then
  verify save requires a new comparison and adds no row. Check reinstating the
  selected item does not restore stale permissions to save.
- With a comparison and relation draft open, edit, replace or remove a
  disposable image through Explorer. After the catalog applies the change,
  the old preview, selection and draft must disappear without an automatic
  search. Repeat while a comparison is running; a late result must not
  reappear. Confirm that a previously committed undo is still available and
  that changing library does not carry drafts or undo actions into its scope.
- Try closing during save and during undo. Confirm there is no unacknowledged
  second mutation and, after reopening, the relation state matches the completed
  database transaction. Undo in the search dialog covers only the last relation
  created through that dialog per library in the current application session.
  The bounded history retains the 16 most recently written catalog/library
  scopes; application exit ends the session, not the saved relation.

## Batch and responsiveness

- First measure time to a useful grid, small wheel scrolls in both directions
  and display-density changes on the representative library (reuse the
  established real-image acceptance set where available). Check for blank
  visible tiles while scrolling and compare against the same machine/build's
  idle baseline; a fixture-only timing does not replace this.
- Start one batch explicitly; verify no more than 16 items are attempted.
  Cancel after at least one commit, reopen or resume, and verify committed
  signatures survive while unprocessed eligible entries remain discoverable.
- Measure the foreground operations actually available during processing,
  including cancel/close and dialog redraw. If the dialog is modal, record
  that grid wheel and density controls are blocked by design; do not report
  them as exercised during processing. Retest grid wheel and density directly
  after cancel/close and record time to usable grid and any visible stalls.
- Report measurements, regressions and untested cases separately. Do not raise
  a match threshold or relax a release gate to make this run pass.
