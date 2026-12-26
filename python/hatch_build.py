"""C# 版の異体字マップを、パッケージの中に入れるビルドフック。

同じファイルを使うため、python/ の下に写しを置かない。
sdist には src/ja_address/ の下に入れるので、sdist から wheel を作るときは何もしなくてよい。
"""

from pathlib import Path
from typing import Any

from hatchling.builders.hooks.plugin.interface import BuildHookInterface


class CustomBuildHook(BuildHookInterface):  # type: ignore[type-arg]
    def initialize(self, version: str, build_data: dict[str, Any]) -> None:
        # 編集可能インストールでは、リポジトリのファイルを直接読む（_itaiji.py）
        if version == "editable" or Path(self.root, "src/ja_address/itaiji.tsv").is_file():
            return

        source = Path(self.root).parent / "src/JaAddress.Core/Resources/itaiji.tsv"
        if not source.is_file():
            raise FileNotFoundError(f"{source} がありません。")
        target = "src/ja_address" if self.target_name == "sdist" else "ja_address"
        build_data["force_include"][str(source)] = f"{target}/itaiji.tsv"
