# Lumine v2 製品競争力・創作ワークフロー・技術構成 再監査（初期ベースライン）

- 記録日: **2026-11-21（JST）**
- Tracking: [Issue #816](https://github.com/Kataage/Lumine/issues/816)
- 調査対象: `Kataage/Lumine`、v2 `develop`、旧v1.1.0は製品要件の参照のみ
- 調査開始時の `develop` HEAD: `eae45e0177eb1edd21d5df3f9eb0469518975735`（PR #815 を含む）
- **Status: initial evidence inventory / NOT final adoption decision**
- 原則: 実装確認、公式の機能説明、第三者の実測、推測、要検証を混ぜない。CI green ≠ 完成品の品質。

## 0. 監査の理由と結論の前提

2026年9月の監査はデスクトップフレームワーク、画像デコード、SQLite、Windows監視、AI推論基盤について深く調査した。一方、2026-10のv2製品再監査 [v1-product-gap-audit](../v1-product-gap-audit.md) は「旧Lumineの製品機能に戻す」ことが主要な比較軸であり、**外部製品とAI画像制作者のタスク完遂を同条件で比較する証拠**が不足していた。

2026-11-21に公開されたTsumikiをきっかけに、作り直し自体ではなく**何を最適化する製品なのか**を再検討する。現在の.NET 10/Avalonia/NativeAOTを捨てる判断、または絶対に残す判断を先取りしない。

## 1. エビデンスの付け方

| コード | 意味 | 採用判断に使えるか |
|---|---|---|
| CODE | 対象コミットのソースで確認 | 実装の存在・境界は判定可、使用感は別 |
| REPO-DOC | 自製品の仕様・テスト文書 | 意図/試験設計。実装済みの保証ではない |
| OFFICIAL | 競合の公式サイト・公開記事の説明 | 競合が「主張している」事実 |
| MEASURED | 同一条件・再現可能な実機計測 | 条件一致後に性能比較可能 |
| UNKNOWN | 一次資料／動作確認が不足 | 未実装・劣っていると断定しない |

※以下で「競合が先行」と書く場合も、主に **OFFICIAL 対 CODE/REPO-DOC** の比較であり、第三者による品質優劣の断定ではない。

## 2. 競合一次資料（2026-11-21確認）

| 対象 | 公式ソース | この段階で確認できること | 未確認・留保 |
|---|---|---|---|
| **Tsumiki v1.0** | https://studiomasakaki.com/articles/12959649/ | 生成画像の取り込み、Forge/ComfyUI/NovelAIメタデータ、プロンプト/モデル/LoRA/Seed検索、SFW/NSFW切替、日本語タグ連携、WD14付きLoRAデータセット作成を作者が紹介 | 実アプリの再現テスト、全機能の制約、RAM/VRAM/速度の独立測定、ソース構成は未検証 |
| **Diffusion Toolkit** | https://github.com/RupertAvery/DiffusionToolkit | AI生成画像のメタデータ検索・閲覧。リリース文書にはComfyUI workflow/raw metadata検索の記述あり | 形式別の適合率・取り込み速度は未測定 |
| **Hydrus Network** | https://hydrusnetwork.github.io/hydrus/getting_started_searching.html | タグとシステム属性のpredicateを組み合わせる検索 | AI生成画像メタデータへの対応範囲やUXは別調査 |
| **Eagle** | https://en.eagle.cool/ | スマートフォルダ、タグ、重複整理、各種制作連携・MCPを公式サイトで案内 | 画像生成固有のプロンプト検索、原画像保持方式、Tsumikiとの性能差は不明 |
| **Breadboard** | https://github.com/cocktailpeanut/breadboard/releases | 公式リリース記録で画像カード・フィルタ等を確認 | 現行の製品方向、画像管理の現行機能と安定性は要再検証 |

**重要:** Tsumikiの「数十万枚・メモリ負荷」などの公開値をLumineと直接比較しない。ライブラリ内画像形式、画素数、キャッシュ状態、測定機材、操作負荷が一致しない。WebView等の内部採用技術も一次証拠がなければ断定しない。

## 3. Lumine v2 の実コード/文書の初期点検

| 確認対象 | 証拠 | 初期判断 |
|---|---|---|
| 基盤 | [README](../../README.md) | .NET 10、Avalonia 12、SQLite、libvips、Windows NativeAOT（REPO-DOC） |
| ユーザータグ・評価・ステータス・検索 | [LibraryModels](../../src/Lumine.Library/LibraryModels.cs) `AssetUserMetadata`, `AssetQuery`; [search-core](../search-core.md) | 実装されている検索APIの対象を確認（CODE/REPO-DOC） |
| 日本語2文字の通常テキスト検索 | [search-core](../search-core.md) | CJK bigram+FTS5による filename/notes/tags等の検索。「Danbooru辞典同義語検索」とは別（REPO-DOC） |
| 画像EXIF | [LibraryRepository.Exif](../../src/Lumine.Library/LibraryRepository.Exif.cs) | 撮影機材/ISO/GPS等の保持。PNGの生成ワークフロー抽出を示す証拠ではない（CODE） |
| 制作履歴のデータモデル | [CreativeArchiveModels](../../src/Lumine.Library/CreativeArchiveModels.cs) | GenerationGroupには Prompt/NegativePrompt/ModelName/Sampler/Scheduler/Steps/CFG/WorkflowJson の項目がある（CODE）。**自動抽出したことの証拠ではない** |
| 生成画像の自動解析→個々の画像へ紐付け→検索 | 上記Repository/検索APIの点検範囲 | 一貫した経路をまだ確認できない（UNKNOWN）。全ソース追跡、データベースDDL、UIとfixture検証が必要 |
| 大量画像Viewer | [product-acceptance](../product-acceptance.md)、[PR #815](https://github.com/Kataage/Lumine/pull/815) | NativeAOTでの自動受入と方向優先lookaheadの修正実績。ただし画面外先読みの自然スクロール実機承認は未済（REPO-DOC） |
| Tsumiki型の学習データセット編集/外部制作アプリ連携 | 現時点のLibrary/App点検範囲 | この段階では確認できず（UNKNOWN）。未実装と断定しない |

### 現時点での最も重要な設計上の疑問
`GenerationGroup`がプロンプト情報を**保存できる**ことと、生成結果ファイルの埋め込み情報を**自動で解析・検索できる**ことは別能力。将来の「意味検索」より先に、画像生成環境で既に得られる決定的なメタデータを構造化し検索できるかを優先検証する。

## 4. ユーザー作業タスク — 10シナリオの実測仕様

| ID | 実際に達成する操作 | 合格の根拠（スクリーンキャプチャ＋手順＋時間） |
|---|---|---|
| U01 | ComfyUI生成PNGを登録→プロンプト/モデル/LoRA/Seedを確認 | parse成否、原データ復元性、UI操作数 |
| U02 | Forge/A1111画像のパラメータで絞る | 形式混在、AND/NOT、未知値 |
| U03 | NovelAI画像も同じ検索画面で探す | タグ/パラメータ正規化と原文保持 |
| U04 | 日本語「金髪」「ツインテール」とDanbooru英語タグで検索 | 辞書と形態の違い、false positive |
| U05 | LoRA名+Checkpoint名+Seedの複合条件で特定画像を探す | 正確な一致/不存在時no-match |
| U06 | 生成情報を失った画像へ手動/自動タグを付ける | userとmachine tagを明確に区別 |
| U07 | 同一画像・近似画像・アップスケール元を追跡 | 重複の定義と可逆操作 |
| U08 | ComfyUI再生成・CLIP STUDIO編集へ戻る | 保存済みworkflowの復元可否と失敗時の導線 |
| U09 | 選別画像→WD14→キャプション修正→LoRA学習用エクスポート | 一括/個別編集、元画像非破壊、kohya等の形式 |
| U10 | 生成からWork/GenerationGroup/Publicationまで追跡 | 差分/公開版の並び・履歴の正確さ |

各シナリオは**5点満点の主観評価だけ**にしない。検証に使った画像セット、作業成功率、操作数、所要時間、誤検索率、失敗からの復帰、RAM/VRAM/ディスク増加、初回/再起動を記録する。

## 5. 性能/品質の比較条件

1. 全製品を同じWindows PC / 同じライブラリコピー / 同じディスク条件で計測する。NVIDIA GPUの型番とドライバ、CPU/RAM、解像度、画像の形式・画素分布を記録。
2. ライブラリ規模: 4k現実データ、10k/100k代表セット、可能なら400k超。大量件数は実画像と合成fixtureを混ぜた場合の境界を記録。
3. 起動・初画面有用表示・自然ホイール前後・遠距離ジャンプ・詳細表示・検索 first useful resultをCold/Warm別に測定。
4. メモリはidle/ピーク、VRAM、ファイルI/O、キャッシュ容量、バックグラウンド終了時間を別々に記録。
5. 画像品質、向き、ICC、透過、アニメ、メタデータ改変、原本の不変性を検証する。
6. Tsumikiの実行バイナリ/実機スクリーンが未入手なら **benchmark UNKNOWN** のままにする。宣伝文の数値を採用しない。

## 6. 初期の優先順位（仮説）

- **P0 / 調査**: 生成メタデータの入力フォーマットとSQLite schema/index/UI検索の実装状況をコード・テストで確定する。旧機能の見逃しを防ぐ。
- **P0 / 調査**: 画像管理→制作再利用のU01–U10を現v2で試し、競合の公式説明に対するギャップを証拠化する。
- **P0 / 継続**: #634/#805/#803/#635等、既存の実機承認待ちIssueは残し、CI成功のみで閉じない。
- **P1 / 候補**: 生成メタデータ抽出・構造化検索 / Danbooru・日本語同義語 / 保存検索（スマートフォルダ）/外部アプリ再編集導線。
- **P1 / 候補**: 重複・派生関係 / タグ支援 / 学習データセット出力。ただし優先度は実タスクの効果測定後に確定。
- **P2 / 候補**: semantic/vision/reranker/agentなど重いAI機能。既知のメタデータで正確に解ける問題をAIで置換しない。
- **決定保留**: .NET/Avaloniaの維持・部分再設計・全面再構築。同条件benchmarkで必要性を示してからADRにする。

## 7. まだ完了していないこと / 次の具体的調査

- `src/Lumine.Library`全DDL、生成メタデータのreader/parser、UI導線、テストfixtureの横断監査。
- Tsumikiの利用条件・配布物を入手できる場合に実際の操作比較。利用規約を遵守し、コードや資産の流用はしない。
- Tsumiki/他競合の実機検証。公式記事は機能主張の根拠であり、第三者の独立ベンチ結果ではない。
- 各Uシナリオの実測シート・採否基準・既存Issueとの依存を確定する。
- 項目ごとの `implemented/partial/missing/unverified` 判定表を作り、独立した実装Issueへ分解する。
- 全面改修決定の前に、既存v2の設計資産とユーザーデータ互換・移行/ロールバックを評価する。

## 8. 調査と報告のルール

- 1 Issue = 原則1 PR。#816は「競争力再監査」であり、既存ViewerやUIの変更を混ぜない。
- コメントやIssue説明の更新は **PR / CIを待たず** に報告する。
- 所見には「確認日時」「取得元」「証拠レベル」を付ける。断定不可能ならUNKNOWN。
- 既存の製品受け入れを迂回しない。新たなIssueはギャップの確認後に作成する。
- AIなしでも高速で使えるlocal-firstを維持しつつ、AI制作者の作業全体の完成度を問う。

## 9. 画像メタデータ抽出の第1次コード追跡（2026-11-21）

- [ImageExifMetadataProbe](../../src/Lumine.Image/ImageExifMetadataProbe.cs): NetVips `GetFields()` から実際に読んでいるのは camera model、lens、focal length、aperture、shutter speed、ISO、撮影日時、GPS。**ComfyUI workflow JSON / Forge parameters / NovelAI の画像生成情報を抽出するコードは、このクラスには含まれない**（CODE）。
- [LibraryRepository.Exif](../../src/Lumine.Library/LibraryRepository.Exif.cs): `asset_exif_metadata` への保存項目も上記撮影EXIFに限定（CODE）。
- [CreativeArchiveModels](../../src/Lumine.Library/CreativeArchiveModels.cs): `GenerationGroupInfo` / `GenerationGroupCreate` にPrompt、モデル名、Sampler、Scheduler、Steps、CFG、WorkflowJson等の保存フィールドは存在（CODE）。これは画像個別の原ファイルからのメタデータ自動抽出やLoRA・Seed検索を保証しない。
- [LibraryModels](../../src/Lumine.Library/LibraryModels.cs): `AssetQuery` の条件はSearchText、RequiredTags、Rating、Favorite、Status、Color、Folder等で、LoRAやSeedの専用predicateをこの型では公開していない（CODE）。
- `src/Lumine.Image` の現在のソース構成と `src/Lumine.Library` のファイル一覧では、明示的なForge/ComfyUI/NovelAI parser moduleは確認できていない。ただし複数ファイルに埋め込まれた処理や別プロジェクトまで排除できず、**リポジトリ全体としての実装不存在はまだUNKNOWN**。

**暫定的な事実:** Coreが「画像の撮影EXIFを扱える」ことと「画像生成情報を構造的に取り込み、検索できる」ことの間には、確認できる実装上の差分がある。これを修正Issueへ昇格する前に、production/testコード全体で既存機能の有無を確定する。

## 10. 2026-11-29 更新 — 競合最新版と固定基準の再確認

- Lumine `develop` は `eae45e0177eb1edd21d5df3f9eb0469518975735` のまま。PR #815 (2026-11-11) 以降の製品コード変更を確認していない。
- Tsumiki の公開記事は 2026-11-29 更新、v1.4.0 が最新版として記載されている。出典: https://studiomasakaki.com/articles/12959649/ （2026-11-29検索取得。通常のページopenはcache missだったため、検索取得の公式記事本文で確認。実行バイナリ未入手）。
- v1.2: 日本語タグ辞書、Undo、モデル系統・形式によるフィルタ、関連画像、Eagle取り込み改善。v1.3: Forge系生成条件のコピー、ComfyUI workflowコピー、ファイル移動・改名での管理情報保持。v1.4: スマートフォルダの手動include/exclude、Undo、CLIP STUDIO起動/画像クリップボード。ローカルエージェント連携も記事に記載されているが、認証・API仕様・実装方法はUNKNOWN。
- Eagle公式もスマートフォルダ、外部アプリREST API、AI連携を説明している。https://en.eagle.cool/ ; https://en.eagle.cool/blog/post/eagle4-build21 ; https://en.eagle.cool/blog/post/eagle4-build22 。したがって連携性はTsumikiだけの比較軸ではない。
- これらはすべてOFFICIAL（機能主張）であり、独立した性能・操作品質評価ではない。Tsumikiの配布はFANBOX支援者向け。無断でソース/資産/配布物を取得・転用しない。

## 11. 2026-11-29 — v2の画像生成情報の経路を追加監査

固定したGit tree（233 entries、truncated=false）から主要なImage/Library/Appコードとテスト計19ファイルの関連語を調査し、下記の明示的なモデル・SQL・UI・テストを読んだ。全ファイルの意味的レビューではないため、リポジトリ全体の絶対的な不存在の断定ではなく、**現行の公開モデル・保存・検索経路の機能差**として記録する。行番号は固定SHAのファイル基準。

| 機能 | v2 判定 | 具体的根拠 |
|---|---|---|
| 通常タグ・評価・メモ検索 | Implemented | `LibraryRepository.Search.cs` L16-24, L1080-1088: filename/relative_path/notes/tags_text をFTSに入れる。 |
| 撮影EXIF | Implemented | `ImageExifMetadataProbe.cs`, `LibraryDatabase.cs` L551以降: 撮影情報の取得・保存。 |
| 手動Generation Group | Implemented | `CreativeArchiveDialogs.cs` L426-548: TextBox等への手入力; `LibraryRepository.CreativeArchive.cs` L105-127: 保存; `LibraryDatabase.cs` L336-362: groupとmembership。 |
| 生成情報の個別画像への自動紐付け・raw保存 | Missing in inspected v2 path | `LibraryDatabase.cs` L38-575 の全CREATE TABLEに、asset単位の生成情報/LoRAレコードはなく、groupのprompt/workflow欄とは別。Imageのprobeにも該当するparserは未確認。 |
| LoRA/Checkpoint/Seedの構造化検索 | Missing in inspected v2 path | `LibraryModels.cs` のAssetQueryに専用predicateなし。FTS書込み対象にも生成情報なし。 |
| 自動生成情報のテスト | Unverified | 主要Library/Image smokeを調べたが、確認したテストは手入力groupの保存等。 |
| 手動制作履歴と公開記録 | Implemented | `ProductAcceptanceFunctionalScenario.cs` L160-200; `tests/Lumine.Library.Smoke/Program.cs` L2216-2264: 手動作成、順序、contextの保持。 |
| クリップボード | Partial | `ContextualAssetDetailPanel.cs` L2043-2088 はフルパスのテキストコピー。画像・Workflowのclipboard互換は未確認。 |
| スマートフォルダ/永続include/exclude・Undo | Unverified / schema gap | 全DDLにはsaved query/override専用tableなし。既存フィルタ機能と区別する。 |
| 自動/近似重複、学習データセット、外部アプリ再編集、Agent API | Unverified | 専用経路の意味的調査と実操作を別途行う。 |

### 11.1 重大な旧機能の継承漏れ

旧Go/Wails開発で [Issue #175](https://github.com/Kataage/Lumine/issues/175) が2026-09-19の [PR #206](https://github.com/Kataage/Lumine/pull/206)（merge commit `dd2d88866f42e0cf24e5122a66092f01fed1de79`）によって完了していた。PR記録はasset単位のraw/normalized metadata、parser version・source size/mtimeによる再解析、ComfyUI PNG/APNG/WebP/JPEG、A1111互換Parameters、LoRA/seed/model/sampler、trigger知識とPrompt Studio連携を記載。変更ファイルには `internal/generationmeta/parser.go`, `internal/domain/generation_metadata.go`, `internal/infrastructure/db/migrations/012_generation_metadata.sql` が含まれる。

旧マージSHAのテストソースを取得し、`TestNormalizeComfyPromptExtractsCoreGenerationSettings`, `TestNormalizeA1111CompatibleParameters`, `TestSplitMetadataPrefixRecognizesComfyWebPExif`, `TestGenerationMetadataRepoAndLoRAKnowledge` の存在を確認した。今回これらのテストを実行したわけではない。

v2 #395は手動Generation Groupと履歴の復元をscopeとしており、#175のasset単位自動解析・再利用とは異なる。**release/v1.1.0だけを機能監査の起点にしたため、後続の旧開発資産が再設計時の検討対象から漏れた可能性が具体化した。** 旧実装をそのまま移植することは求めないが、仕様/fixture/失敗事例の再利用候補を正式に棚卸しする。

## 12. 生成メタデータ再設計候補（採否は次の独立Issue）

### 12.1 一次資料による入力契約
- ComfyUI公式 SaveImage/metadata docs: https://github.com/Comfy-Org/docs/blob/main/built-in-nodes/SaveImage.mdx ; https://github.com/Comfy-Org/docs/blob/main/development/api-development/workflow-metadata.mdx ; https://github.com/Comfy-Org/ComfyUI/blob/master/nodes.py 。標準PNGの`prompt`はAPI graph、`workflow`はUI graphになり得る。保存設定、カスタムnode、再エンコードで欠損する。全graphの任意テキストをpositive prompt扱いしない。
- Forge公式実装: https://github.com/lllyasviel/stable-diffusion-webui-forge/blob/main/modules/images.py 。PNG parameters、EXIF UserComment、NovelAIのJSON Commentなどを扱う。形式推定を単一拡張子や曖昧な文字列だけで行わない。
- NovelAI公式FAQ: https://docs.novelai.net/en/faq/ ; https://docs.novelai.net/en/image/vibetransfer/ 。保存された画像のメタデータから条件を復元できる場合がある一方、クリップボード等を経由すると情報が失われ得る。
- 競合参考: https://github.com/RupertAvery/DiffusionToolkit/releases 。raw metadata/workflow data 検索の記述あり。既存製品の仕様を自社実装のコピー元にしない。

### 12.2 推奨する検証順
1. 小さなparser比較：A) 現行NetVips経由、B) bounded PNG chunk/EXIF readerとtyped parser、C) 外部ライブラリ。実画像の解析正確性、NativeAOT互換、I/O、破損・巨大圧縮チャンク、キャンセルを比較する。依存を採用する場合はライセンスを確認。metadata-only経路で画像全体をデコードしないことを目標とする。
2. 保存：asset/source revision/parser versionごとにrawと正規化を分離。プロンプト/negative、複数モデル/LoRAと重み、Seed（符号なし64bitを想定しSQLite格納形式を検証）、sampler/scheduler/steps/CFG、サイズ、workflow、項目ごとのprovenance/unknownを定義。ユーザー所有のタグ・group・履歴を上書きしない。source変更時は旧解析をstaleにし、DB更新はtransaction/bounded batch、再開・キャンセル可。
3. 検索：正規化IDによるexact match、AND/OR/NOT、raw text、source type、欠損値を区別。FTS/構造化索引をbenchmarkし、既存のfilename/notes/tags indexと分離する選択肢を比較する。検索候補取得はkeyset、UIは既存Filterの情報構造から再評価。
4. 実用UI：選択画像の出典と原文表示、コピー/ファイルへのworkflow export、保存検索、再利用アクションを順次追加。外部プロセス起動/clipboardはユーザー操作からのみ。ネットワーク公開/Agent APIは別の安全設計（既定off、ローカル限定・認証・権限制御・ログから秘密を除外）が必要。
5. 性能：4k/10k/100k件で既存閲覧のfirst useful result・scroll・shutdown gateを変更せず比較。既存100k FTS rebuildの未解決課題 #774 と混同しない。新しいmetadata収集はforegroundを妨害せず、失敗画像は閲覧可能なまま再試行できること。

### 12.3 今後の独立Issue分解案
| 順序 | 優先度 | 作業 | 前提 |
|---|---|---|---|
| 1 | P0 | 生成メタデータの入力契約・parser比較・fixture/ADR | #816で仕様/旧資産を確定、実装開始条件を合意 |
| 2 | P0 | asset単位の生成メタデータ保存・差分取り込み | 1 |
| 3 | P0 | プロンプト/Checkpoint/LoRA/Seed複合検索＋UI | 2 |
| 4 | P1 | 保存検索/スマートフォルダと手動例外・Undo | 3 |
| 5 | P1 | ComfyUI/Forge/CLIP STUDIO再利用・workflow export | 2 |
| 6 | P1 | 日本語Danbooru・tag alias・exact/partial query grammar | 3 |
| 7 | P1 | 近似重複・派生候補・非破壊整理 | fixture/精度検証 |
| 8 | P1 | dataset workspace/タグ編集・安全なexport | 2,6 |
| 9 | P1 | 外部エージェント/API連携の権限・監査設計 | 2,3 |
| 10 | P2 | AI tagger/embedding/rerankerの実測比較と統合 | 3,6,既存#397/#385ゲート |

#816では調査と仕様候補のみ。別Issueの実装を並行着手しない。実アプリの対照測定がまだないため、U01-U10の実機評価、architecture最終ADR、旧Prompt Studio以外の機能漏れ監査は残る。新仕様候補が妥当でもCIだけで製品品質の承認とはしない。

## 13. 2026-11-29 — 再構築直前の旧開発版を監査基準へ追加

旧release/v1.1.0のGit treeは160 entries、再構築直前の2026-09-23 JSTにマージされた旧PR #280のtreeは411 entries（ともにtruncated=false）。後者の固定点は [7edee6b50c5b38d5034e164b85eab6994cf88dda](https://github.com/Kataage/Lumine/tree/7edee6b50c5b38d5034e164b85eab6994cf88dda) とする。最新の旧開発履歴を対象にするので、v1.1.0だけで製品仕様を判断しない。これは旧コードを移植する方針ではない。

| 旧機能（旧treeでDDL/APIソース確認） | v2の状態（固定developのDDL/API比較） | 方針 |
|---|---|---|
| 007: ai_asset_analysis / ai_jobs | AI専用テーブル・実行層なし | 将来の任意AI基盤。永続job、取消、失敗/再開を要件化。旧ランタイム非移植 |
| 008: ai_semantic_embeddings / SemanticSearchAssets / ListSimilarAssets | FTS5/CJK/手動tag。ベクトル検索APIなし | P2: 正確な検索と類似ランキングを別モード。属性条件に誤ヒットしない設計・benchを先行 |
| 009: advanced_vision_runs / assets、RunAdvancedVision、画像別履歴 | 手動Work/Group/Relation | P2: 詳細分析・複数画像比較は通常閲覧から切り離す。永続履歴の価値を再検証 |
| 010: custom_model_profiles / CRUD・複製 | generation_groups.model_name（手動text） | P1: モデル正規化とユーザー定義profileの区別。metadata検索の後に判断 |
| 011: prompt_projects / assets / variants / versions、CreatePromptVersion / restore | GenerationGroupにprompt/workflowを手入力 | P1: AIなしでも使える再利用・比較・版管理を独立feature候補。旧情報のexport/import検討 |
| 012: asset_generation_metadata / lora_trigger_knowledge | asset EXIFとgroup contextを別保存。生成情報のasset検索契約なし | P0: #818でparser、raw保全、LoRA/seedの契約を比較、後続でDB・検索・UI |
| 015: ai_tag_suggestions / ReviewTaggerSuggestions | user tagsとrating等 | P2: 提案/承認/却下・provenance・user所有metadata分離。辞書検索は非AIで先行 |

旧 [internal/commands](https://github.com/Kataage/Lumine/tree/7edee6b50c5b38d5034e164b85eab6994cf88dda/internal/commands) と [DB migrations](https://github.com/Kataage/Lumine/tree/7edee6b50c5b38d5034e164b85eab6994cf88dda/internal/infrastructure/db/migrations) の上記DDLと公開methodを取得した。実行結果ではない。旧PR #250/#270/#272/#274/#276/#278/#280は意味検索のcoverage/保存/I/O競合/ページング/実行provider/モデル常駐/状態表示に対する修正記録であり、「旧AIが完成していた」という意味ではない。

旧データの扱い: v2 architecture文書は旧DB互換/移行を非要件としている。これは現行決定として尊重するが、ユーザーが旧Prompt Project、LoRA知識、手動履歴を持つ場合の価値喪失は新製品仕様で再検討する。旧DBをv2として直接開く／破壊的migrationをしない。必要性が確認できればread-only exporter → 版付き中間形式 → explicit import/preview/conflict reportの別Issueにする。AI embeddings等の派生データは互換を仮定せず再生成可否を確認。ユーザー明示決定なしに既存migration方針は変更しない。

## 14. 競合比較範囲の更新（2026-11-29）

Tsumiki v1.4.0の公式検索取得結果を再確認: https://studiomasakaki.com/articles/12959649/ 。直接取得はcache miss、検索結果に同日の更新とスマートフォルダ/CLIP STUDIO連携が記載される。別のAI生成専用製品も候補に追加する。

- [CyberHub](https://github.com/cyberdeliaAI/CyberHub): READMEでlocal-firstの生成画像検索/Prompt Library/Danbooru toolkit、複数生成UIのmetadata対応を公称。運用負荷、ライセンス、実装/リリース実績は個別に検証する。
- [Omera](https://github.com/BerryUIKI/Omera): READMEで複数形式のmetadata indexing、workflow JSON、モデル/seed等の構造化を公称。品質や安定性は未実測。
- [Diffusion Toolkit Tips](https://github.com/RupertAvery/DiffusionToolkit/blob/master/Diffusion.Toolkit/Tips.md) / [Releases](https://github.com/RupertAvery/DiffusionToolkit/releases): raw metadata/workflow検索・NovelAI関連修正の公開記録。単一形式に閉じる設計で十分かを再検討。

比較対象を増やす目的は機能数競争ではなく、U01-U10の操作課題を複数の製品が解決しているかを見ること。FFI、フレームワーク、性能優劣はREADMEから推測しない。ComfyUI公式SaveImageとmetadata文書を再確認し、`prompt`と`extra_pnginfo`の区別、保存無効時・再エンコード時の欠損を#818の入力条件にする。

## 15. アーキテクチャ3案 — 暫定判断

| 方案 | 便益 | コスト/リスク | 判断 |
|---|---|---|---|
| A: 現行v2へ個別機能を順次追加 | 最短で機能を増やせる | UI/検索/metadataの責務が分散し、旧版の問題を再発させるおそれ | 無計画な継ぎ足しは不採用 |
| B: v2 Coreは維持し製品層を部分再設計 | NativeAOT、SQLite/keyset、仮想化Viewer、source revision、bounded schedulingの既存資産を利用。生成metadata・統合検索・制作導線を分離して進められる | schema拡張、UI情報設計、性能回帰検証が必要 | **暫定推奨**。以下の実測で反証可能 |
| C: 新フレームワーク/全Core再構築 | Bでは満たせない具体的制約がある場合の選択肢 | 既存の受入証拠と機能を失う、実機検証や再実装を再度必要とする | 現時点で採用根拠なし。新しい同条件benchmarkで判断 |

現行 [architecture](../architecture.md) の兄弟module非依存を守る。Bの候補: 生成metadata専用のAOT対応契約/抽出moduleをCore参照のみで分離、Libraryが正規化済み結果を永続化し、Appがcoordinatorで接続する。ImageやViewerに別moduleを直接参照させない。既存Image decode経路を必須にせず抽出コストを独立測定する。検索は一つの利用者向けquery仕様で、userタグ/生成情報/将来のAI由来情報のprovenanceを内部で分ける。UIは画像キャンバス優先のまま、複合検索/保存検索/制作再利用をタスク別に設計。新module、table、型、閾値の採用は#818以降の計測に委ねる。

守る条件: NativeAOTと現行Core性能ゲート、原本非破壊、MemoryOnly既定（[ADR 0001](../adr/0001-thumbnail-storage-policy.md)）、AI無効時の利用、既存v2のmetadata/Work/Relation/Publication保持。旧ADRにはPersistentDiskとMemoryOnly比較の実測とOSキャッシュ順序の交絡が既に明記される。競合との比較でもapplication cold / OS cache cold / warmを混同しない。現行既定を無断変更しない。

Bを再検討する条件: 複数の現実ライブラリで、正しい実装・同条件・適切なcache政策のもとでも、既存Coreがユーザー必須の動線や応答性を達成できないことを再現し、ボトルネックがUI framework/DB/image engine等の交換を必要とする証拠がある場合。比較対象側で同一タスクが満たせることも測る。Cに移る前にmigration、既存テスト、実装費用を記録し、明示承認を得る。

## 16. 製品比較の実施プロトコル（まだ未実施）

実機と競合バイナリが利用可能になった時点で、U01–U10を以下の共通手順で測る。競合のFANBOX支援・配布物の入手は権利者の条件に従い、無断購入/取得をしない。既存ライブラリの原本は変更せず、操作検証はコピーで行う。

| 項目 | 測定条件/判定 |
|---|---|
| 事前設定 | 正確なapp version/commit, OS/CPU/GPU/RAM, disk、設定、画像数・サイズ分布、cache policy、初期DB/index状態、入力dataset manifestを保存 |
| 正確性 | fixtureごとのgolden result、欠損/unknownを別集計。検索のprecision/recall（完全一致条件では期待ID集合との一致）、誤認識・欠落を記録。生成情報がない画像を誤って補完しない |
| 操作負担 | U01–U10それぞれ完遂可否、クリック/キー操作、完遂秒数、誤操作・復帰、初回/習熟後。機能がない場合はN/Aでなく未達、未実施はUNKNOWN |
| 閲覧 | 初回有用表示、通常/逆方向スクロール、遠方seek、detail表示、前景操作とbackground indexingの競合。p50/p95/max、停止時間、idle settleを分ける |
| 大量画像 | 4k実画像、10k/100kの明示した実/合成混在、可能なら400k規模。各規模で取り込み時間・検索結果初画面・再起動復旧、ピーク/idle memory、VRAM、DB/index/cache増加、handles/CPU/I/Oを記録 |
| 再現性 | 同一入力と隔離データroot、順序を交互化。最低3試行、個々の値も保持し、OS coldを保証できないときは明示。画像の表示サイズ/件数、品質設定を揃える |
| 失敗 | crash、原本変更、user metadata喪失、キャッシュ無制限、検索結果不一致は個別blocker。既存 #397/#634/#635 実機承認を自動で済ませない |

比較結果は app / version / dataset / task / run / expected / actual / status(pass/fail/unsupported/unknown) / duration / operations / memory / notes / evidence の行単位で保存。性能目標を競合の宣伝数値に合わせて後付けしない。既存1,500ms fast-scroll gateなどは維持した上で、自然スクロール等の実使用での目標を測定後に追加する。

## 17. 調査の区切りと実装へ進む条件

2026-11-29時点、code/official-sourceで判断できる範囲の初期監査をレビュー対象とする。#817は文書PRであり、#816を全完了としてcloseしない。残る実機検証・競合比較は独立Issueに切り出して証跡を追う。#818は直接ソースで確認したメタデータ機能差を対象とするため、競合ベンチ結果が未取得でも、**監査文書のレビュー/マージ後**に独立したfixture/parser比較へ進める。競合結果がないまま性能優位や最終アーキテクチャを確定しない。既存AI導入ゲートは維持する。

追加確認した現行12ファイル（CoreViewerShell、ProductNavigationViews、AppSettingsStore、ProductSettingsView、DetailViewerControl、LibraryRepository.Navigation/Bulk、FileSourceIdentityProbe、AppHost、WindowsLibrarySyncService、ManagedTagPicker、LibraryFileTypes）の関連箇所では、手動group作成のApp→repository経路とsource identity用SHA-256 fallbackを確認。source identityはperceptual/duplicate searchとは別。生成情報の専用保存/検索が存在するという反証は得られなかったが、全文・全UIの意味的レビューおよびWindows実行テストではない。#817は製品コードを変更しない。
