# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

JaAddress は日本の住所を正規化する .NET ライブラリ（net10.0）。[geolonia/normalize-japanese-addresses](https://github.com/geolonia/normalize-japanese-addresses) の C# 移植版。

住所データは Geolonia 住所データ v2（アドレス・ベース・レジストリ由来、CC BY 4.0）を使用。

## 公開リポジトリとしての注意

JaAddress は OSS として公開している。TODO.md・CHANGELOG.md・コードのコメント・テスト・コミットメッセージ等には、
利用側のプロジェクトや社内の固有名詞（プロジェクト名・テーブル名・データベース名・取引先や媒体の名前・社内のファイルパス等）を書かない。
利用側のデータで見つけた問題や計測結果は「企業データベースの住所」「求人の勤務地の住所」のような一般的な表現で書く。
テストやコメントの例に実データ由来の会社名・店舗名・番地を使わない。架空の名前・番地（`株式会社サンプル`、`1-2-3` 等）に置き換える。

## Commands

```bash
# ビルド
dotnet build

# 全テスト実行
dotnet test

# 特定プロジェクトのテストのみ
dotnet test tests/JaAddress.Core.Tests/

# 単一テスト実行
dotnet test --filter "FullyQualifiedName~ParseAsync_SplitRemainder"

# API 起動（data/ ディレクトリが必要）
dotnet run --project src/JaAddress.Api

# データ取得（全都道府県）
dotnet run --project src/JaAddress.DataBuilder -- --output ./data

# データ取得（特定都道府県）
dotnet run --project src/JaAddress.DataBuilder -- --output ./data --pref 東京都

# データ取得してアーカイブにまとめる（.tar.gz / .tgz / .zip）
dotnet run --project src/JaAddress.DataBuilder -- --archive ./ja-address-data.tar.gz

# Python 版のテスト・リント（python/ で実行。初回は python -m pip install --editable . --group dev）
pytest
ruff check . && ruff format --check . && mypy
```

## Python 版

- `python/` にある（パッケージ名 `ja-address`、import 名 `ja_address`、Python 3.11 以降、実行時の依存なし）。
- C# 版を正とする。解析の動作は C# 版で先に変え、`tests/fixtures/cases.json` にケースを足してから Python 版に移す。
- 異体字マップは C# 版の `Resources/itaiji.tsv` をそのまま使う（`python/hatch_build.py` がパッケージに入れる）。
- 版番号は `Directory.Build.props` の `Version` と `python/pyproject.toml` の `version` を揃える。

## 対象の .NET

- 対象は net10.0 だけ。JaEntityName と方針を揃えている（.NET 8 は 2026-11-10 にサポートが終了）。
- CI では、同じビルドを .NET 11 ランタイムでもテストする。手元で試すときは、.NET 11 ランタイムを入れて
  `DOTNET_ROLL_FORWARD=LatestMajor dotnet test --no-build --configuration Release` を実行する。

## NuGet パッケージとリリース

- `JaAddress.Core` はパッケージ ID `JaAddress`、`JaAddress.DataBuilder` は dotnet tool `JaAddress.DataBuilder`（コマンド名 `jaaddress-databuilder`）として nuget.org に公開する。
- パッケージ共通の情報と `Version` は `Directory.Build.props` にある。パッケージ用の README は各プロジェクト直下の `README.md`。
- リリース手順: `Directory.Build.props` の `Version`・`python/pyproject.toml` の `version`・CHANGELOG を更新し、main にマージしてから `v{Version}` のタグを push する。
  `.github/workflows/publish.yml` が Trusted Publishing で nuget.org に公開し、Python 版の wheel と sdist を添付した GitHub Release を作る
  （タグとどちらかの版番号が一致しない場合や、タグが main にない場合は、公開する前に失敗する）。Python 版は PyPI には公開しない。
- 一度公開した版は削除できない（非表示にできるだけ）。

## Architecture

### プロジェクト構成

- **`JaAddress.Core`** — 実装の中心。`IAddressService` / `AddressService`、モデル、`AddressParseOptions`、`AddressParseResult`。`AddJaAddress()` 拡張メソッドでDI登録。
- **`JaAddress.Api`** — ASP.NET Core Minimal API。`/parse`（GET/POST/TSV）と `/prefectures` エンドポイント。Swagger UI あり。
- **`JaAddress.DataBuilder`** — Geolonia API からデータを取得してローカル JSON として保存する CLI（`System.CommandLine`）。dotnet tool として配布する。

### データフロー

1. `DataBuilder` が `https://japanese-addresses-v2.geoloniamaps.com/api` から JSON を取得し、以下の構造で保存:
   - `data/ja.json` — 都道府県・市区町村一覧
   - `data/ja/{都道府県名}/{市区町村名}.json` — 町字データ
2. `AddressService` はこれらのファイルを遅延読み込みし、メモリキャッシュ（都道府県: フィールド変数、町字: `ConcurrentDictionary`）で保持する。

### 住所パース手順（`AddressService.ParseAsync`）

1. 入力文字列が都道府県名で始まるか照合（完全前方一致）
2. 残りが市区町村名で始まるか照合（長い名前を優先して誤検知防止）
   - 一致しない場合の補正は、区名のみ（`北区…`）→ 郡名の省略（`熊取町…`）→ 市区町村名の省略（町字からの逆引き）の順に試す
3. `SplitRemainder=true` の場合、さらに町字・Street（`1丁目`等）・Block（`2-3`等）に分割
   - 町字が見つからない場合は、`oaza_cho` が空で `koaza` だけの行の名前を町字として読む（直後に丁目・番地・小字が続くか、住所がそこで終わる場合だけ）
   - それでも見つからない場合は、入力の先頭の「大字」「字」を外して通常の町字を探し直す（採用する条件は同じ）
   - 京都市では、町字の前の通り名（`烏丸通四条下る` 等）を先に読み取り `KyotoStreet` に返す
4. `NormalizeNumber=true`（デフォルト）の場合、全角数字・ハイフン類を事前に半角変換
5. `JaAddressOptions.FoldItaiji=true`（既定 false）の場合、異体字（旧字体）を正規形へ畳み込んでから照合。入力と辞書名称の双方に同じマップ（`ItaijiFolder`／埋め込み `Resources/itaiji.tsv` ＋利用者追加分）を適用する。1文字→1文字変換のためオフセット計算に影響しない。出力の `City.Name`／`Town.Name` は辞書の元表記（正式表記）を保持する

### 町字 JSON のフォーマット

`{市区町村}.json` の各行は `oaza_cho`（大字・町名）・`chome`・`chome_n`・`koaza`（小字）等を持つ。`AddressService` とテスト用フィクスチャは同じ形式を使う。

### テスト

xUnit + `IClassFixture` パターン。`AddressServiceFixture` がテンポラリディレクトリに最小限の JSON を生成してDIコンテナを構築する。
`JaAddress.Integration.Tests` はリポジトリ直下の `data/`（DataBuilder の出力）を使い、`data/` がなければスキップする。
