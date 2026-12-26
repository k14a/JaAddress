#!/usr/bin/env python3
"""JaEntityName の異体字の対応表から、JaAddress の Resources/itaiji.tsv を作る。

使い方: python3 tools/update-itaiji.py <JaEntityName のフォルダ>

正は JaEntityName の data/variant-chars.json。字の追加・修正はそちらで行い、このスクリプトで取り込む。
住所の照合では入力と辞書の両方を畳み込むので、企業名では利用者が選ぶ optional（嶋→島 など）もすべて使う。
"""

import json
import sys
from pathlib import Path

TARGET = Path(__file__).resolve().parent.parent / "src/JaAddress.Core/Resources/itaiji.tsv"
MARKER = "# ---- ここから下は tools/update-itaiji.py が作る。直接編集しない ----"


def main() -> None:
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    data = json.loads((Path(sys.argv[1]) / "data/variant-chars.json").read_text(encoding="utf-8"))

    lines = [MARKER]
    for section in ("standard", "optional"):
        lines += ["", f"# {section}"]
        for entry in data[section]:
            # 文字数が変わると住所のオフセット計算が壊れるため、BMP の外の字（𠮷 など）は入れない
            lines += [f"{char}\t{entry['to']}" for char in entry["from"] if ord(char) <= 0xFFFF]

    header = TARGET.read_text(encoding="utf-8").split(MARKER)[0].rstrip("\n")
    TARGET.write_text(header + "\n\n" + "\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    print(f"{TARGET}: {sum('\t' in line for line in lines)} 件")


if __name__ == "__main__":
    main()
