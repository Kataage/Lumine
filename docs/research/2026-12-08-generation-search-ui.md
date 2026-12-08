# Generation search UI — #833

Baseline: develop 4c59f4988f0fcb8af2456cb63bf6faaab673580a (#831); postmerge Core 47990609991 successful.

## Stage 1
A bounded UI draft validates typed terms independently of UI controls, preserves literal whitespace/case, normalizes NFC, retains explicit scope and snapshots list contents. Empty draft is clear; an empty group or invalid term is an error. A non-current coverage plus typed/family/status predicate is rejected explicitly because the repository requires a current envelope. Pending coverage is not confirmed Missing. The selection applies to an existing AssetQuery without losing ordinary conditions. Structural comparison prevents equivalent applies from causing redundant count/page work when wired in Stage 2/3. No database or Viewer changes in Stage 1.

## Remaining integration
- Explicit Apply/Cancel/Clear editor within existing Browse, keyboard/accessibility, scrollable narrow layout. No live query on draft edits. Existing filter and search clear semantics remain independent.
- Audit query ownership in MainWindow.ApplyBrowseQueryAsync / CoreViewerRuntime.ApplyQueryAsync before exposure: cancellation alone is not sufficient after a session swap. Serialize UI rebind, cancel superseded reads, guard runtime identity and stale results, join before teardown. Avoid repeated unbounded count/rank. Show incomplete coverage separately; do not imply metadata is proof of execution.
- Parser-backed end-to-end App/Viewer tests, narrow and keyboard recovery, unchanged performance/NativeAOT gates. Physical acceptance remains independent.

Stage 1 has not been compiled or run locally; CI evidence must be checked before promotion. Do not mark the UI complete.

## Stage 2 prepared
Filter flyout opens a bounded modal editor with typed terms, AND/OR/NOT, exact/contains, scope, family/status/coverage, explicit Apply/Cancel/Clear. Browse state, chip, no-match recovery and AssetQuery integration preserve ordinary constraints. The modal is closed on toolbar disposal and cannot publish after disposal. Existing dialog size helper and focus restoration are reused. UI shell query cancellation/serialization and pending-result messaging remain Stage 3; no merge until tested. No local UI or compile evidence for this stage.
