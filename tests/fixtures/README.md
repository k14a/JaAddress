# 共有のテストケース

C# 版（`tests/JaAddress.Core.Tests/SharedCasesTests.cs`）と Python 版（`python/tests/test_shared_cases.py`）の両方が読む。
解析の動作を変えるときは、ここにケースを足して、両方の版が同じ結果を返すことを確かめる。

- `addresses/`：テスト用の住所データ。形式は DataBuilder の出力と同じ。実データを模した架空の構成で、全国の町字は入っていない。
- `cases.json`：1 行が 1 ケース。

| 項目 | 内容 |
| --- | --- |
| `input` | 入力 |
| `service_fold_itaiji` | `AddressService` の異体字の畳み込み（省略時 `false`） |
| `options` | 解析の設定。書いていない項目は既定値 |
| `expected` | 解析結果。書いていない項目は、値がない（`null`・空文字列・`false`・`0`） |
| `failure` | 解析できない場合の理由（`expected` の代わりに書く） |
