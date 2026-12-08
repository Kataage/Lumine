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

## Stage 3 prepared
Latest-only Browse queue serializes the whole Prepare/count/rank/swap/rebind operation. Pending older requests skip; active pre-commit count/rank receive cancellation and run off Dispatcher; the session commit and mandatory rebind are joined before the next request or runtime teardown. Capture original indices for cancellation recovery without repeating rank. Guard final UI publication against stale requests and runtime retirement. Typed-query no-match text and active chip tooltip explicitly describe indexed-only results, not a claim about actual pending counts. Coverage-only browsing remains independent; users can reapply after indexing. Automatic live refresh of typed results is not implemented. Queue cancellation/drain smoke added; actual parser-backed UI and race verification remain Stage 4. No local execution evidence.

Stage 3 follow-up: explicit `生成検索結果を更新` in the active filter flyout bypasses equivalent-query suppression so newly projected images can be discovered without clearing the conditions. No polling or automatic repeated count/rank. Retiring toolbar disposal is idempotent and a faulted joined query does not prevent runtime cleanup. A committed intermediate session must still be rebound before the newest request; transient frame/focus behavior and physical timing remain Stage 4 verification.

## Stage 4 prepared (mounted acceptance)
New headless App smoke creates valid PNG bytes with actual iTXt metadata, scans into MainWindow, runs the real parser/cache/projection, drives the actual editor Apply/Cancel buttons, checks exact Viewer IDs by relative path, same-stage versus asset-wide, role, Partial/Missing versus pending, explicit refresh, narrow footer/focus, deterministic pre-read supersession and post-swap library switch. Controlled ingestion opt-out is scoped to the test and restored; existing automatic-ingestion checks and gates stay unchanged. Captures editor/no-match visual evidence. Test-only barriers are null in production. No local Windows execution; CI remains required. Physical acceptance and quantitative latency are not proven by this smoke.

Stage 4 follow-up: additional mounted OR/NOT (including unknown Missing), ordinary filename/sort, clear-with-ordinary-search preservation, all three narrow footer actions at 500x400 DIP, and close during a prepared query. Exact-head tests not yet verified. The dialog layout measurement is synthetic headless, not a physical small monitor or high-DPI certification.

## Stage 4 CI repair
Exact head ad691ba failed Build release (Core48020231211, windows-core job147319314305) with CS0119 at GenerationSearchUiSmoke.cs:87, test helper `Button(Window,string)` shadowing the Avalonia type used by `Button.ClickEvent`. Renamed helper to `FindButton`; no test expectation or gate relaxed. Independent audit found the editor owner was held through the asynchronous query after the modal had closed. Release the modal reference before applying the selection, and drive the actual editor Apply in the post-swap library-switch regression, asserting that closed-dialog ownership has ended. Latest-head CI is required; no local Windows execution.
