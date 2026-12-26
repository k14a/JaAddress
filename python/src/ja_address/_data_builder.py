"""Geolonia 住所データを取得してローカルに保存するコマンド（ja-address-data）。

C# 版の JaAddress.DataBuilder と同じ構造で保存する。
"""

import argparse
import json
import logging
import shutil
import sys
import tarfile
import tempfile
import time
import urllib.error
import urllib.request
import uuid
import zipfile
from collections.abc import Sequence
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from urllib.parse import quote

from ja_address._service import _city_name

logger = logging.getLogger("ja_address.data")

BASE_URL = "https://japanese-addresses-v2.geoloniamaps.com/api"
ARCHIVE_EXTENSIONS = (".tar.gz", ".tgz", ".zip")
_MAX_ATTEMPTS = 3
_MAX_WORKERS = 5


def fetch(url: str) -> bytes | None:
    """URL の内容を返す。404 なら None。それ以外の失敗は 3 回まで試す。"""
    request = urllib.request.Request(url, headers={"User-Agent": "ja-address-data (https://github.com/k14a/JaAddress)"})
    for attempt in range(1, _MAX_ATTEMPTS + 1):
        try:
            with urllib.request.urlopen(request, timeout=30) as response:
                content: bytes = response.read()
                json.loads(content)  # 途中で切れた応答を保存しない
                return content
        except (OSError, ValueError) as error:
            if isinstance(error, urllib.error.HTTPError) and error.code == 404:
                logger.warning("データが存在しません (404): %s", url)
                return None
            if attempt == _MAX_ATTEMPTS:
                raise
            logger.warning("取得に失敗しました（%d/%d）: %s: %s", attempt, _MAX_ATTEMPTS, url, error)
            time.sleep(attempt)
    raise AssertionError("ここには来ない")


def build(output: Path, prefecture: str | None = None) -> int:
    """住所データを output に保存し、保存した市区町村の数を返す。prefecture は都道府県名の部分一致。"""
    root = fetch(f"{BASE_URL}/ja.json")
    if root is None:
        raise RuntimeError("都道府県一覧の取得に失敗しました。")
    output.mkdir(parents=True, exist_ok=True)
    (output / "ja.json").write_bytes(root)

    targets = [
        (row["pref"], _city_name(city))
        for row in json.loads(root)["data"]
        if prefecture is None or prefecture in row["pref"]
        for city in row["cities"]
    ]

    def save(target: tuple[str, str]) -> bool:
        prefecture_name, city_name = target
        content = fetch(f"{BASE_URL}/ja/{quote(prefecture_name)}/{quote(city_name)}.json")
        if content is None:
            return False
        directory = output / "ja" / prefecture_name
        directory.mkdir(parents=True, exist_ok=True)
        (directory / f"{city_name}.json").write_bytes(content)
        return True

    saved = 0
    with ThreadPoolExecutor(_MAX_WORKERS) as executor:
        try:
            for number, done in enumerate(executor.map(save, targets), start=1):
                saved += done
                if number % 50 == 0:
                    logger.info("進捗: %d/%d 市区町村", number, len(targets))
        except BaseException:
            executor.shutdown(wait=False, cancel_futures=True)
            raise
    return saved


def create_archive(source: Path, archive: Path) -> None:
    """source の中身を 1 つのアーカイブにまとめる。一時ファイルに書いてから置き換える。"""
    archive.parent.mkdir(parents=True, exist_ok=True)
    temporary = archive.with_name(f".{archive.name}.{uuid.uuid4().hex}.tmp")
    paths = sorted(p for p in source.rglob("*") if p.is_file())
    try:
        if archive.name.lower().endswith(".zip"):
            with zipfile.ZipFile(temporary, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as zip_file:
                for path in paths:
                    zip_file.write(path, path.relative_to(source).as_posix())
        else:
            with tarfile.open(temporary, "w:gz") as tar_file:
                for path in paths:
                    tar_file.add(path, path.relative_to(source).as_posix())
        temporary.replace(archive)
    finally:
        temporary.unlink(missing_ok=True)


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="ja-address-data", description="Geolonia 住所データをローカルに保存します")
    parser.add_argument("-o", "--output", type=Path, default=Path("data"), help="出力先のフォルダ（既定: data）")
    parser.add_argument("-p", "--pref", help="取得する都道府県名（部分一致）。省略すると全都道府県。例: --pref 東京都")
    parser.add_argument(
        "-a",
        "--archive",
        type=Path,
        help="1 つのアーカイブにまとめて出力する（.tar.gz / .tgz / .zip）。指定したときは --output を使わない",
    )
    args = parser.parse_args(argv)
    archive: Path | None = args.archive
    if archive is not None and not archive.name.lower().endswith(ARCHIVE_EXTENSIONS):
        parser.error(f"対応していないアーカイブ形式です（{' / '.join(ARCHIVE_EXTENSIONS)} のみ）: {archive}")

    logging.basicConfig(level=logging.INFO, format="%(message)s", stream=sys.stderr)
    # アーカイブを作るときは、以前のデータが混ざらないよう新しい一時フォルダに取得する
    output: Path = args.output if archive is None else Path(tempfile.mkdtemp(prefix="ja-address-data."))
    try:
        saved = build(output, args.pref)
        if archive is not None:
            create_archive(output, archive)
        logger.info("%d 市区町村のデータを保存しました: %s", saved, archive or output)
        return 0
    except KeyboardInterrupt:
        logger.error("処理を中断しました。")
        return 1
    except (OSError, ValueError, RuntimeError) as error:
        logger.error("データの取得に失敗しました: %s", error)
        return 1
    finally:
        if archive is not None:
            shutil.rmtree(output, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
