"""異体字（旧字体・許容字体）の畳み込み。"""

import logging
from collections.abc import Mapping
from importlib.resources import files
from pathlib import Path
from types import MappingProxyType

logger = logging.getLogger("ja_address")

LOCAL_MAP_FILE_NAME = "itaiji.local.tsv"


def _read_default_map() -> str:
    """既定のマップを読む。配布パッケージに入れたもの（hatch_build.py）がなければ、C# 版のファイルを読む。"""
    resource = files("ja_address").joinpath("itaiji.tsv")
    if resource.is_file():
        return resource.read_text(encoding="utf-8")
    return (Path(__file__).parents[3] / "src/JaAddress.Core/Resources/itaiji.tsv").read_text(encoding="utf-8")


def _parse(text: str, source: str) -> dict[str, str]:
    result: dict[str, str] = {}
    for number, line in enumerate(text.splitlines(), start=1):
        stripped = line.strip()
        if not stripped or stripped.startswith("#"):
            continue
        columns = stripped.split("\t")
        if len(columns) < 2 or len(columns[0]) != 1 or len(columns[1]) != 1 or max(columns[0], columns[1]) > "\uffff":
            # C# 版と同じく、BMP の 1 文字 → 1 文字だけを受け付ける
            logger.warning(
                "異体字マップの行を読み飛ばしました（BMP の 1 文字 → 1 文字ではない）: %s:%d", source, number
            )
            continue
        result[columns[0]] = columns[1]
    return result


class ItaijiFolder:
    """異体字を正規形（新字体など）に置き換える。1 文字 → 1 文字なので、文字列の長さは変わらない。

    優先度は、既定のマップ < map_path のファイル < データのフォルダの itaiji.local.tsv < additional。
    """

    def __init__(
        self,
        map_path: str | Path | None = None,
        data_directory: str | Path | None = None,
        additional: Mapping[str, str] | None = None,
    ) -> None:
        merged = _parse(_read_default_map(), "itaiji.tsv")
        paths = [Path(map_path)] if map_path is not None else []
        if data_directory is not None and (Path(data_directory) / LOCAL_MAP_FILE_NAME).is_file():
            paths.append(Path(data_directory) / LOCAL_MAP_FILE_NAME)
        for path in paths:
            if path.is_file():
                merged |= _parse(path.read_text(encoding="utf-8-sig"), str(path))
            else:
                logger.warning("異体字マップファイルが見つかりません: %s", path)
        for source, target in (additional or {}).items():
            if len(source) != 1 or len(target) != 1:
                raise ValueError(f"異体字の対応は 1 文字 → 1 文字で指定してください: {source!r} → {target!r}")
            merged[source] = target
        for source, target in merged.items():
            if target in merged:
                logger.warning("異体字マップに連鎖変換があります: %s → %s", source, target)
        self._map = merged
        self._table = str.maketrans(merged)

    @property
    def map(self) -> Mapping[str, str]:
        """変換元 → 変換先（読み取り専用）。"""
        return MappingProxyType(self._map)

    def fold(self, value: str) -> str:
        """文字列中の異体字を正規形に置き換える。"""
        return value.translate(self._table)
