import tarfile
import zipfile
from pathlib import Path
from urllib.parse import unquote

import pytest

from ja_address import AddressService, _data_builder

FIXTURES = Path(__file__).parents[2] / "tests/fixtures/addresses"


def fake_fetch(url: str) -> bytes | None:
    path = FIXTURES / unquote(url.removeprefix(_data_builder.BASE_URL + "/"))
    return path.read_bytes() if path.is_file() else None


def test_build(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(_data_builder, "fetch", fake_fetch)
    # 東京都の 5 市区町村のうち、八王子市はデータがない（404）
    assert _data_builder.build(tmp_path, "東京") == 4

    assert not (tmp_path / "ja/大阪府").exists()
    assert (tmp_path / "ja/東京都/新宿区.json").read_bytes() == (FIXTURES / "ja/東京都/新宿区.json").read_bytes()
    assert AddressService(tmp_path).get_towns("東京都", "新宿区")


@pytest.mark.parametrize("name", ["data.zip", "data.tar.gz", "data.tgz"])
def test_archive(tmp_path: Path, monkeypatch: pytest.MonkeyPatch, name: str) -> None:
    monkeypatch.setattr(_data_builder, "fetch", fake_fetch)
    archive = tmp_path / "out" / name

    assert _data_builder.main(["--archive", str(archive), "--pref", "大阪府"]) == 0

    if name.endswith(".zip"):
        with zipfile.ZipFile(archive) as zip_file:
            names = zip_file.namelist()
    else:
        with tarfile.open(archive) as tar_file:
            names = tar_file.getnames()
    assert sorted(names) == ["ja.json", "ja/大阪府/大阪市中央区.json", "ja/大阪府/大阪市北区.json"]
    assert [p.name for p in archive.parent.iterdir()] == [name]  # 一時ファイルを残さない


def test_unsupported_archive() -> None:
    with pytest.raises(SystemExit) as error:
        _data_builder.main(["--archive", "data.rar"])
    assert error.value.code == 2


def test_failure_keeps_existing_archive(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    def failing_fetch(url: str) -> bytes | None:
        raise OSError("接続できません")

    monkeypatch.setattr(_data_builder, "fetch", failing_fetch)
    archive = tmp_path / "data.zip"
    archive.write_bytes(b"old")

    assert _data_builder.main(["--archive", str(archive)]) == 1
    assert archive.read_bytes() == b"old"
