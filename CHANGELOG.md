# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Changed

- 住所データで大字の欄が空の「小字だけの行」にある名前（鳥取市の `古海` 等）を、通常の町字が見つからない場合に `Town` として返す。
  名前の直後に丁目・番地・小字が続くか、住所がそこで終わる場合に限る。町字が取れていた住所の結果は変わらない。
  `GetTownsAsync` の一覧には含めない。C# 版と Python 版の両方が対象。
- 住所データの町字に付いていない「大字」「字」を付けた入力（住所データ `○○` ↔ 入力 `大字○○5番地`）でも町字を返す。
  ほかの方法で町字が見つからず、名前の直後に丁目・番地・小字が続くか、住所がそこで終わる場合に限る。`Town` は住所データの表記になる。
  町字が取れていた住所の結果は変わらない。C# 版と Python 版の両方が対象。

## [0.4.0] - 2026-12-26

### Removed

- **[破壊的変更]** .NET 8 対応。`JaAddress` と `JaAddress.DataBuilder` の対象は .NET 10 以降になる
  （.NET 8 は 2026-11-10 に Microsoft のサポートが終了）。.NET 8 で使う場合は 0.3.0 を使う。

### Added

- `AddressParseResult.KyotoStreet`：京都市の住所で町字の前に書かれた通り名（`烏丸通四条下る` 等）を読み取り、その後ろを町字・番地として分割する。
  従来は町字が取れないか、通り名の先頭を町字（`烏丸` 等）として読んでいた。API の `/parse` 応答と TSV 出力（最後の列）に `kyotoStreet` を追加。
- Python 版（[`python/`](python/README.md)、パッケージ名 `ja-address`）。C# 版と同じ入力に同じ結果を返す。住所データを取得する `ja-address-data` コマンドを含む。
  PyPI には公開せず、GitHub Release に wheel と sdist を添付する。
- `SECURITY.md`：脆弱性の報告方法。

### Changed

- 枝番の「の」を番地に含める（`5番地の1` → Block「5-1」。従来は Block「5」で、`の1` が Remainder に残っていた）。
- `第3号4番地`・`第4番地` を番地として読む（Block「3-4」・「4」）。福井県に多い書き方。
- 地番の冠称として、甲・乙などに加えてカタカナ（`イ部6番地`・`ロ6番地`・`ハの6番地`）を Koaza に読む。石川県・島根県に多い書き方。
- 辞書では「町」の付かない町字を「町」付きで書いた住所（辞書 `中里` ↔ 入力 `中里町1-2`）の番地が取れるようにした。
- 既定の異体字マップを JaEntityName と同じ対応表にした（40字 → 430字）。`FoldItaiji=true` のときに `靱`/`靭`・`檜`/`桧`・`淵`/`渕` 等の
  表記の違いも吸収する。字の追加・修正は JaEntityName の `data/variant-chars.json` で行い、`tools/update-itaiji.py` で取り込む。
- Docker のベースイメージ（.NET 10）を更新。
- `v*` のタグを push すると、nuget.org への公開に加えて、Python 版を添付した GitHub Release を作る。

### Fixed

- 住所と辞書の照合が、実行環境の言語設定に左右される比較（`string.StartsWith` の既定）になっていたのを、文字コードどおりの比較に直した。
  互換漢字（U+FA10 の「塚」等）で書かれた住所は、これまでどおり通常の漢字の町字に一致する。このとき Remainder と、辞書にない小字（Koaza）の互換漢字も通常の漢字になる。
- `NormalizeNumber=true` で、町字名や建物名の長音（ー）まで `-` に変わる問題を修正。`流通センター`・`ユーカリが丘` 等の町字が見つからず、
  Remainder の建物名も `サンプルタワ-` のようになっていた。長音は、番地の区切りとして数字の間などに書かれたものだけを変換する。
- .NET 11 で実行したとき、緯度・経度に余分な端数が付く問題を修正（`139.6917` が `139.69169999999999731699062977` になっていた）。
  .NET 11 で `double` から `decimal` への変換が変わったため、住所データの座標を `decimal` で直接読む。
- 郡名を省いた町村の住所が、別の市区町村や町村名の一部の町字として読まれる問題を修正。市区町村名の省略を町字から逆引きする補正より先に、
  郡名の省略を補正する。例：`奈良県川西町結崎1-2` → City「磯城郡川西町」（従来は「橿原市」）、
  `奈良県王寺町王寺1-2` → Town「大字王寺」、Block「1-2」（従来は Town「王寺」、番地なし）。
  市区町村名を省いて町村名と同じ名前の町字から書いた住所（橿原市川西町を `奈良県川西町…` と書いたもの）は、町村のほうを採用する。
- `JaAddressOptions.FoldItaiji` の説明が実際の動作と逆だったのを修正（`City.Name`・`Town.Name` は畳み込み後ではなく辞書の表記で返る）。

## [0.3.0] - 2026-11-18

### Added

- NuGet パッケージとして公開する準備。`JaAddress.Core` をパッケージ ID `JaAddress` として、
  `JaAddress.DataBuilder` を dotnet tool `JaAddress.DataBuilder`（コマンド名 `jaaddress-databuilder`）としてパッケージにする。
  共通の情報は `Directory.Build.props`、パッケージ用の README は各プロジェクト直下の `README.md`。
  シンボルパッケージ（`.snupkg`）と SourceLink に対応。
- `.github/workflows/publish.yml`：`v*` のタグを push すると、Trusted Publishing で nuget.org に公開する。
- `JaAddress.Core` の公開 API に XML ドキュメントコメントを追加し、パッケージにドキュメントファイルを含める。

### Changed

- `JaAddress.Core`・`JaAddress.DataBuilder` の対象を `net8.0;net10.0` に広げた（.NET 8 以降で利用可能）。
  テストも両方のフレームワークで実行し、CI に .NET 8 を追加した。
- DataBuilder：.NET 8 では、zip のアーカイブを同期版の `ZipFile.CreateFromDirectory` で作成する（非同期版は .NET 10 以降のみ）。
- DataBuilder の Dockerfile：対象フレームワークが複数になったため、`dotnet publish` に `-f net10.0` を指定する。

## [0.2.0] - 2026-11-12

### Added

- DataBuilder：`--archive <ファイル>` オプションを追加。取得したデータを 1 つのアーカイブファイル（`.tar.gz` / `.tgz` / `.zip`、
  拡張子で判定）にまとめて出力する。新しい一時ディレクトリに取得してからまとめるため、以前のデータの残りが混ざらない。
- `JaAddress.DataBuilder.Tests`：アーカイブの作成（相対パス・日本語のファイル名の往復、上書き、未対応の拡張子）のテストを追加。
- 異体字（旧字体・許容字体）の畳み込み機能（`JaAddressOptions.FoldItaiji`、既定 false のオプトイン）。
  有効時、入力住所文字列と住所辞書の名称の双方に変換マップを適用してから照合するため、
  「須惠町」(惠) と「須恵町」(恵) のような字体の揺れを吸収できる（NFKC では畳み込まれない）。
- 既定の異体字マップを埋め込みリソース `Resources/itaiji.tsv` として同梱。
  `JaAddressOptions.ItaijiMapPath`（外部 TSV）、データディレクトリ直下の `itaiji.local.tsv`、
  `JaAddressOptions.AdditionalItaiji`（コード）で利用者が追加・上書き可能。
- `IItaijiFolder` を DI で公開（呼び出し側で同じマップを再利用可能）。
- `AddressParseOptions.FoldItaiji`（`bool?`）でリクエスト単位の無効化に対応。
- API：`JaAddress:FoldItaiji` / `JaAddress:ItaijiMapPath` 設定、各 `/parse` エンドポイントの
  `foldItaiji` パラメータ、`POST /parse` の `foldItaiji` フィールドを追加。
- `JaAddress.Integration.Tests`：リポジトリ直下の `data/`（DataBuilder 生成の本番相当データ）を
  そのまま読み込む結合テストを追加。`data/` が無い環境ではスキップされる。
- `AddressParseResult.Koaza`：`SplitRemainder=true` で町字のあとに小字があれば読み取り、その後ろを丁目・番地として分割する
  （例：`保原町大泉字大地内95-5` → Town「保原町大泉」、Koaza「字大地内」、Block「95-5」。従来は小字と番地を Remainder に残していた）。
  辞書の小字と「字」の有無を問わず照合する。API の `/parse` 応答と TSV 出力に `koaza` を追加。
- `IAddressService.ParseWithReasonAsync` を追加。解析できなかったときの理由（`AddressParseFailureReason`：`PrefectureNotFound` /
  `CityNotFound`）を `AddressParseOutcome` で返す。`ParseAsync` の動作は変わらない。

### Changed

- **[破壊的変更]** `Dockerfile.api` の既定の `ASPNETCORE_ENVIRONMENT` を `Development` から `Production` に変更。
  Swagger UI を使う場合は `-e ASPNETCORE_ENVIRONMENT=Development` を付ける。
- CI：GitHub Actions を更新（checkout v7 / setup-dotnet v6）し、Dependabot（Docker イメージ・GitHub Actions）を追加。

### Fixed

- BestEffort 解析で、町名が続けて重複する入力（`東京都港区西麻布西麻布1丁目2番3号`）の丁目・番地が取れない問題を修正。
- BestEffort 解析で、都道府県名が複数回出てくる入力（`A社(東京都中央区の食堂) 東京都中央区日本橋本石町1-2-3`）の解析に失敗する問題を修正。
  すべての出現位置から解析し、最も詳細に取れた結果を採用する。
- 丁目省略形（`都町5-6`）で、辞書にない丁目番号まで丁目として読んでいた問題を修正（Block が `6` になっていた）。
- `NormalizeOaza=true` で、「大字」を外した一致が、より長く一致する町字より優先されていた問題を修正
  （`本城東2丁目1-2` が Town「大字本城」になっていた）。
- 慣習として町村名の前に島名を書いた住所（`東京都八丈島八丈町三根`・`東京都三宅島三宅村坪田`）の市区町村が取れない問題を修正。
  辞書（アドレス・ベース・レジストリ）には島名がないため、島名を読み飛ばす。町村名がなく島名だけの場合（`東京都八丈島三根`）は
  島名を町村名として読み、`Corrected` を true にする。対象は町村名が島名を含まない八丈島（八丈町）・三宅島（三宅村）。
- 町字名・小字名の漢数字・全角数字を算用数字で書いた入力が一致しない問題を修正（`SplitRemainder=true`）。
  辞書の名前の数字を算用数字にした表記とも照合する（例：`美園2条1丁目2` → Town「美園二条」、`北1条西2丁目3` → Town「北一条西」、
  `古町通5番町` → Town「古町通五番町」。従来は町字以下が空で Remainder に残っていた）。名前の末尾の数字は変換しない。
  "N丁" で終わる町字（`蔵前町二丁`）が `蔵前町2丁目` の "丁目" の途中まで一致する場合は採用しない。
- 数字を含む辞書の小字（札幌の `十一丁目北`、岩手の `１４地割` 等）を丁目・番地より優先して読む
  （`平和通11丁目北6-19` を Street「11丁目」＋番地なし、`村崎野14地割453-5` を Block「14」と読んでいた）。
  直後に丁目・番地が続くか住所がそこで終わる場合に限る。
- 地番の冠称（甲・乙・…・癸）の直後に数字が続く場合、冠称を Koaza として読み番地を取る（`来迎寺甲2621-4` → Koaza「甲」、Block「2621-4」）。
- 小字のあとの番地を丁目省略形・漢字丁目形として読まない（`北崎町井田1-1` を Street「1丁目」・Block「1」と読んでいた。小字のある地域に丁目はない）。
- ヶ・ケの表記揺れで町字・市区町村が見つからない問題を修正。小書きのヶ・ヵ・ゖ をケに畳み込んでから照合する（入力と辞書名称の双方。
  `FoldItaiji` によらず常に有効）。例：`さいたま市岩槻区古ヶ場1丁目3-7` → Town「古ケ場」、`横浜市保土ヶ谷区` → City「横浜市保土ケ谷区」。
  出力は辞書の表記。辞書に同じ町字がヶ・ケ両方の表記で重複している場合は、両方の丁目・小字を使う。

### Security

- `Microsoft.OpenApi` を推移的依存の 2.4.1 から 2.7.5 へ明示的に引き上げ（`JaAddress.Api`）。
  循環スキーマ参照によるスタックオーバーフローの脆弱性 [GHSA-v5pm-xwqc-g5wc](https://github.com/advisories/GHSA-v5pm-xwqc-g5wc)（高）に対応。
- Docker イメージを chiseled 版（shell なし）に変更し、root 以外のユーザー（UID 1654）で実行するようにした。ベースイメージは digest で固定。
  Linux でホストのディレクトリをマウントする場合は `--user` の指定が必要。

## [0.1.1] - 2026-07-08

### Added

- DataBuilder 用 `Dockerfile` を追加（.NET SDK なしで Docker から住所データ取得が可能に）
- `JaAddress.Api` 用 `Dockerfile.api` を追加（API のコンテナ実行が可能に）
- API の全エンドポイント（`GET /parse`・`POST /parse`・`POST /parse/tsv`）に `split_remainder` パラメータを追加
- `NormalizeNumber` で長音符（U+30FC）・マイナス記号（U+2212）をハイフンとして正規化

### Fixed

- `SplitRemainder=true` 時に番地/番（"7番地"・"1番"）が丁目として誤判定される問題を修正し、`Block` として正規化するよう変更
- 市区町村逆引き補正で1文字の町字が誤マッチする問題を修正

### Changed

- 番号形式の番地（"1番20号"・"7番地5"）を "1-20"・"7-5" に正規化（`SplitRemainder=true`）
- 漢字丁目形（"一丁目"）を数字丁目形（"1丁目"）に正規化（`SplitRemainder=true`）
- `AddressService` の `ja.json` 読み込みを `LoadJaRootAsync` に集約してキャッシュ化し、`GetPrefecturesAsync`・`GetCitiesAsync`・`AggregateSubCityTownsAsync` 間で共有
- `GetCitiesAsync` の結果を `ConcurrentDictionary` でキャッシュ化（`ParseAsync` 大量呼び出し時のパフォーマンス改善）

## [0.1.0] - 2026-06-03

### Added

- 都道府県・市区町村・町字・丁目・番地への住所分解（`AddressService.ParseAsync`）
- 政令指定都市の区、郡に属する町村の正規化
- 郡名・区名・市名の省略補正（`Corrected` フラグで通知）
- 「大字」省略入力の正規化（`NormalizeOaza`、デフォルト有効）
- 全角数字・ハイフン類の半角変換（`NormalizeNumber`、デフォルト有効）
- 前後テキストを含む文字列からの住所抽出（`BestEffort` モード、`Offset` で開始位置を返す）
- 番地以降の建物名を `Remainder` に分離
- 番地と建物名の間の半角・全角スペースの自動トリム
- ASP.NET Core Minimal API（`JaAddress.Api`）
  - `GET /parse` — 住所を1件パース
  - `POST /parse` — 住所を複数件パース（JSON、最大20件）
  - `POST /parse/tsv` — TSV ファイルで住所を一括パース（最大10,000件）
  - `GET /parse/tsv/template` — TSV テンプレートのダウンロード
  - `GET /prefectures` — 都道府県一覧
  - `GET /prefectures/{pref}/cities` — 市区町村一覧
  - `GET /prefectures/{pref}/cities/{city}/towns` — 町字一覧
- Geolonia 住所データ取得 CLI（`JaAddress.DataBuilder`）
- GitHub Actions による CI（ビルド・テスト自動実行）

[Unreleased]: https://github.com/k14a/JaAddress/compare/v0.4.0...HEAD
[0.4.0]: https://github.com/k14a/JaAddress/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/k14a/JaAddress/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/k14a/JaAddress/compare/v0.1.1...v0.2.0
[0.1.1]: https://github.com/k14a/JaAddress/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/k14a/JaAddress/releases/tag/v0.1.0
