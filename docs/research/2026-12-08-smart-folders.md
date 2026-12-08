# #835 保存検索とスマートフォルダー — Stage 1 契約
2026-12-08 / 固定 develop `25544c4b6bbaf2fe0992bf45511a3d91d599847c` / #833 merged、Core48024623042 77/77。マージ後48026995294は確認時進行中。

## 1. 根拠と制約
監査 `2026-11-21-product-competitive-reassessment.md` §12.3 順序4。2026-12-08再確認の公式資料:
- [Tsumiki v2.1.1（12/5）](https://studiomasakaki.com/articles/13036195/): スマートフォルダーの選択とスマホ連携を公称。
- [Eagle search guide](https://en.eagle.cool/blog/post/how-to-search-for-files-in-eagle): 条件による動的集合の公式説明。
- [Diffusion Toolkit Tips](https://github.com/RupertAvery/DiffusionToolkit/blob/master/Diffusion.Toolkit/Tips.md): 手動AlbumとAlbum内検索。動的保存検索との同一性は未確認。
公式主張と独立実測は区別。競合実機・性能未測定。現行treeに専用saved/smart名の実装は見つからず、BrowseFilterState / BuildBrowseQuery / AssetQuery / LibraryRepository.Search / Navigation / LibraryDatabase / AppSettingsStoreの関連箇所を確認。UIの状態は一時的、AppSettingsは表示設定用であり、ライブラリ単位の検索資産ではない。assetsはv2 migrationでAUTOINCREMENT、source_revisionあり。#835では現行Coreを交換しない。

## 2. 採用する契約（実装前に反証可能）
- 保存するのは画像ID一覧やSQLではなく、既存AssetQueryの型付き条件・並び順の版付きsnapshot。検索文字列、タグ名、rating min/max、favorite、status/color、相対folder path、sort、Generation OR-of-AND、scope、role、NOT、family/status/coverage。通常条件と生成条件は既存意味を維持。生成値は大小文字/空白を維持、seedはcanonical uint64。普通の検索語・タグの正規化は既存repositoryの責務。タグ名を保存するためrename後の自動追跡は保証しない（UIで明示し、後日ID参照の要否を評価）。
- snapshotはlibrary単位、安定ID、表示名、単調増加revision、作成/更新時刻。編集は明示保存とexpected revision、古い編集が新しい保存を上書きしない。同名の規則・IDの再利用防止をStage2でテスト。空条件は全画像を意味するため明示確認。条件変更や一時絞り込みは自動保存しない。
- 基本集合 B = 現在の保存条件を満たすlibrary内のasset。例外I=明示追加、E=明示除外、互いに排他的。所属 M=(B ∪ I) − E。未解析・unknownをNOTで真に変えない。手動追加は検索一致でなくユーザー指定と表示する。例外の解除は再評価に戻す。開いたスマートフォルダーへの一時Browse絞り込み T は M ∩ T、並び替えは外側のみ。保存条件と一時条件を一つに混ぜて上書きしない。
- 例外は同一libraryのasset IDに紐づけ、source revisionも保存して現在と照合する案。同じpathの別画像・変更画像に黙って例外を継承しない安全側の決定（通常移動/同一source identityについてrepositoryの挙動をStage2で確定）。原本・タグ・rating・履歴・生成情報は変更しない。削除されたasset/libraryへの例外はFK/明示cleanup。Undoは直前の意図とrevisionを照合し、競合時に拒否。削除Undoは保存条件と例外の原子的復元を設計し、上限超過時は明示拒否。永続的な無制限履歴は作らない。
- 未知版/破損/範囲外データはfail closed、保存レコードを消さず修復の案内。全画像へfallbackしない。保存条件の最大サイズ・名前/件数/例外バッチ上限をStage2で決める。現Stage1は通常検索256文字、タグ128件/128文字、label64、相対path4096、生成8 group/16 term、値1024/role128、NUL/不正Unicode/未知enum拒否。既存Browseは変更しない。
- 選択肢: appsettings JSONは原子的なlibrary/asset FK・revision競合管理に不向き。全条件正規化テーブルは高いmigration/再構成コスト。SQLiteの小さな版付きpayload + 正規化例外テーブルを候補とし、source-generated System.Text.Jsonと手動UTF-8 codecをbounded decode/NativeAOT/unknown-field policyで比較。DB v14はStage2で決定し、過去migrationは編集しない。
- 実行候補: 既存page/count/rankの共通predicateをlibrary内の二層scopeへ拡張し、相関EXISTS/NOT EXISTSで例外を評価する。条件別SQLパラメータnamespaceを分離。keyset/cursorは外側だけ。既存ordinary pathのSQLを変えない場合と比較。巨大INリスト・全ID materialization・フォルダーごとの起動時count禁止。各queryのsnapshotとrevisionは一貫させ、変化は明示更新/通常既存更新経路で反映。4k/10k/100kで空/疎/密/除外/追加/保留・全sort・page/count/rank/取消を期待集合と比較し、既存の全性能gateを維持。400kと実機は別承認。
- UI: Browseの条件を名前付き保存→左ナビから再開。active scope/変更中/保存済みを明示し、条件編集・名前変更・削除・例外指定を別操作。No Match recoveryでまず一時条件解除、次にfolder離脱。自動的に保存定義を消さない。小画面・キーボード・閉じる/切替時の処理回収を実PNGで検証。

## 3. Stage1 実装と未確認
`LibraryRepository.SavedSearchContract.cs` は既存ValidateQueryを再使用するimmutable snapshot境界。ordinaryや生成条件を別の検索実装に置換しない。 `SavedSearchContractSmoke` は全フィールド/uint64/NOT/scope/coverage/リスト変更の隔離/不正入力をテスト。schema/persistence/UIはまだ未実装、テストはCIで確認する。物理環境での承認や競合優位性は未確認。

## 4. Stage 2a — 版付き保存形式の実装
Stage1 Core48029009672 SUCCESS; #833 postmerge Core48026995294 SUCCESS. 採用: explicit little-endian binary v1 (32-bit version and lengths, strict UTF-8, strict 0/1 flags, nullable markers, bounded lists, canonical field order, exact EOF). 最大256KiB、各文字列・group/term/tag件数は契約上限内、未知version・不正UTF-8・truncation・trailing bytes・巨大長を拒否、既存snapshot validationを再使用。JSON source generationもAOT対応可能だが、v1では既定値による欠落フィールドの黙認や未知フィールド処理を別設計にする必要があるため、固定の小さな型付き契約に対して明示codecを選択。一般的な性能優位の主張はしない。SQLはBLOB parameterを使用、条件をSQLとして保存しない。SQLite隔離fixtureで実接続/reopen/byte exactを検証するテストを追加。全sort/coverage/全フィールド/Unicode/uint64/NOT/scopeと全切断位置を検証。製品migration・CRUD・例外・UndoはStage2b以降。過去v8/v10/v12 migration fixtureのdowngradeやfuture schema fixtureに固定versionがあるため、v14追加時に一緒に修正する。現時点で製品schemaはv13のまま、UI変更なし。CI未確認。

## 5. Stage 2b — 製品SQLite保存・CRUD
Additive schema v14 `library-saved-searches`: empty saved_search + override structures, active unique normalized name key (NFC display / NFKC+invariant uppercase key), AUTOINCREMENT id, revision, timestamps, strict BLOB size, FK cascade. Per-library active maximum 256; list is bounded metadata only (no payload decode/count). Single-definition Get is library-scoped and rejects corrupt/unknown/oversized payload, no fallback. Create/update/delete/undo are explicit transactional actions, compare revision, preserve cancellation before commit. Latest deleted definition only is a tombstone; subsequent successful delete purges it and its overrides atomically. Undo restores same ID and payload, refuses stale revision, name collision or full library. User asked general Undo; this bounded deletion policy is a design decision, not an unlimited undo history. Override schema included now to avoid a second migration; insert/update guards require same library, active definition and current asset revision, cascade indexes only on override rows. Stage2c operations/undo token and query use still pending. No existing asset index or data backfill. Legacy v8/v10/v12 downgrade fixtures drop v14 tables, future-schema fixture v15, legacy migration expected v14; actual rollback on late DDL conflict and retained metadata, scope, edit CAS, corruption, reopen, deletion rollback and Undo tests added. Stage2a CI was in progress at start; no local Windows execution and no new passing claims. Additional migration callers/limits/concurrent write coverage to be audited before merge.
