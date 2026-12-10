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
- Open the dialog and wait without starting any command: no signatures may
  be created. Start continuous analysis explicitly; pause during an image
  and between two images. Check accumulated counts, that no new slice starts
  after pause, and that resume skips already committed signatures. Close while
  it is running and verify no writes continue after the dialog has drained.
  Reopen: there is no automatic resume. Starting over skips stored signatures.
- Modify or replace a fixture just ahead of and just behind the continuous
  cursor; verify the run stops when the catalog applies the change, and that
  an old continuation cannot skip the changed entry. Restart explicitly;
  verify the changed revision is eligible again and previous unaffected
  signatures remain. Repeat for an unrelated library change as a scope check.
- Measure the foreground operations actually available during processing,
  including cancel/close and dialog redraw. If the dialog is modal, record
  that grid wheel and density controls are blocked by design; do not report
  them as exercised during processing. Retest grid wheel and density directly
  after cancel/close and record time to usable grid and any visible stalls.
- Separately start browsing-mode analysis from the asset context menu
  (「閲覧しながら類似画像を解析」). The main grid must stay usable: check
  fine wheel movements, visible blank tiles, and display-density changes
  while the run is waiting, idle enough to advance, and pausing. Reopen the
  context menu to read status and committed counts. Verify foreground input
  holds the next slice, and existing generation metadata work never overlaps
  an admitted similarity slice. The current native image can be in flight
  when input starts; the policy only prevents scheduling the next slice.
- Explicit pause must stay paused even if the user stops browsing; only
  the Resume context command can proceed. Restart after a watched source
  change instead of resuming a stale cursor. Exercise library change and
  closing while an image is in flight: committed signatures remain and
  neither work nor cursor transfers to the replacement library.
- Record images processed per minute and pause/close latency with mostly
  pending, mostly ready and sparse-library data. The current one-image lease
  and 50 ms inter-slice yield are provisional, not a Windows performance pass.
- Report measurements, regressions and untested cases separately. Do not raise
  a match threshold or relax a release gate to make this run pass.

### SQL planner preflight, not a Windows gate

Run `python3 tests/research/similarity_pending_keyset_843.py` to compare the
pending-page SQL with and without its rowid seek on a synthetic catalog with
no SQLite statistics. On Linux with 400,000 total rows across four libraries
and sparse pending entries, the fixture returned identical IDs; median / max
per sampled page went from 33.8 / 129.8 ms to 0.36 / 1.30 ms. A ready
one-row library among the same rows took 13.5 ms to exhaust with the seek
versus 0.08 ms on the previous plan. The seek avoids repeated library sorting
without a startup index write; it can still traverse unrelated IDs for a
sparse library. These are in-memory SQL measurements, not end-to-end image
analysis, real library throughput, or a UI performance result.
