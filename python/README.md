# ja-address

日本の住所文字列を、都道府県・市区町村・町字・丁目・番地に分けて正規化する Python ライブラリです。
C# 版 [JaAddress](https://github.com/k14a/JaAddress) の移植で、同じ入力に同じ結果を返します。

- 対象: Python 3.11 以降（ほかのパッケージには依存しません）
- 郡名・区名・市名の省略補正、「大字」の省略、小字、京都市の通り名、異体字（旧字体）に対応
- 前後に別の文字列がある場合の住所の抽出（`best_effort`）

## インストール

PyPI には公開していません。[GitHub Release](https://github.com/k14a/JaAddress/releases) から `ja_address-<バージョン>-py3-none-any.whl` をダウンロードして入れます。

```sh
python -m pip install ./ja_address-0.4.0-py3-none-any.whl
```

## 住所データを取得する

パッケージに住所データは入っていません。`ja-address-data` コマンドで取得します。
C# 版の `jaaddress-databuilder` で取得したデータもそのまま使えます。

```sh
ja-address-data --output ./data               # 全都道府県
ja-address-data --output ./data --pref 東京都   # 特定の都道府県だけ
ja-address-data --archive ./ja-address-data.tar.gz
```

## 使い方

```python
from ja_address import AddressService, ParseOptions

service = AddressService("./data")  # 1 つを作って使い回す

result = service.parse("東京都新宿区西新宿1丁目2-3", ParseOptions(split_remainder=True))
if result is not None and result.town is not None:
    print(result.prefecture.name)  # 東京都
    print(result.city.name)  # 新宿区
    print(result.town.name)  # 西新宿
    print(result.street)  # 1丁目
    print(result.block)  # 2-3
```

解析できなかった理由が必要なときは `parse_with_reason` を使います。
一覧は `get_prefectures()`・`get_cities("大阪府")`・`get_towns("大阪府", "大阪市北区")` で取れます。

### 設定

| `ParseOptions` | 既定 | 内容 |
| --- | --- | --- |
| `split_remainder` | `False` | 町字・丁目・番地まで分ける |
| `normalize_number` | `True` | 全角数字・ハイフン類を半角にしてから解析する |
| `best_effort` | `False` | 文字列の途中にある住所も探す。位置は `offset` に入る |
| `normalize_oaza` | `True` | 「大字」を省略した入力を `大字○○` に照合する |
| `fold_itaiji` | `None` | 異体字を畳み込むか。`None` は `AddressService` の設定に従う |

異体字を畳み込むには `AddressService("./data", fold_itaiji=True)` とします。
`itaiji_map_path`（TSV）・`additional_itaiji`（辞書）・データのフォルダの `itaiji.local.tsv` で対応を足せます。

### 結果

`ParseResult` の `prefecture`・`city`・`town`・`kyoto_street`・`koaza`・`street`・`block`・`remainder`・`corrected`・`offset` は、
C# 版の `AddressParseResult` と同じ内容です。`offset` は文字（コードポイント）単位です。

## 開発

```sh
cd python
python -m pip install --editable . --group dev
pytest
ruff check . && ruff format --check . && mypy
```

変更は C# 版で先に行い、`tests/fixtures/cases.json` のテストケースを足してから、こちらへ移します。

## ライセンス

ライブラリは [MIT License](https://github.com/k14a/JaAddress/blob/main/LICENSE) です。

取得する住所データは、「アドレス・ベース・レジストリ」（デジタル庁）をもとに株式会社 Geolonia が作成した「Geolonia 住所データ v2」です。
ライセンスは [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/deed.ja)（&copy; 2024 Geolonia Inc.）で、データを使うアプリケーションでは出典の表示が必要です。
