from pathlib import Path

import pytest

from ja_address import AddressService, ItaijiFolder, ParseOptions


def test_prefectures(service: AddressService) -> None:
    tokyo = next(p for p in service.get_prefectures() if p.name == "東京都")

    assert (tokyo.latitude, tokyo.longitude) == (35.6895, 139.6917)


def test_cities(service: AddressService) -> None:
    osaka = service.get_cities("大阪府")

    assert [c.name for c in osaka] == ["大阪市北区", "大阪市中央区"]
    assert osaka[0].ward == "北区"
    assert next(c for c in service.get_cities("奈良県") if c.county == "吉野郡").name == "吉野郡吉野町"
    with pytest.raises(ValueError, match="存在しない県"):
        service.get_cities("存在しない県")


@pytest.mark.parametrize(
    ("prefecture", "city", "expected"),
    [
        ("東京都", "千代田区", ["丸の内", "大手町", "二番町"]),
        ("大阪府", "大阪市", ["梅田", "心斎橋筋"]),  # 政令指定都市名：配下の区をまとめる
        ("奈良県", "磯城郡", ["大字結崎"]),  # 郡名：配下の町村をまとめる
        ("東京都", "存在しない区", []),
    ],
)
def test_towns(service: AddressService, prefecture: str, city: str, expected: list[str]) -> None:
    assert [t.name for t in service.get_towns(prefecture, city)] == expected


def test_returned_lists_do_not_share_the_cache(service: AddressService) -> None:
    service.get_cities("大阪府").clear()

    assert service.get_cities("大阪府")


def test_itaiji_priority(tmp_path: Path) -> None:
    custom = tmp_path / "custom.tsv"
    custom.write_text("# コメント\n甲\t乙\n丙\t丁\n不正な行\n", encoding="utf-8")
    (tmp_path / "itaiji.local.tsv").write_text("丙\t戊\n庚\t辛\n", encoding="utf-8")

    folder = ItaijiFolder(custom, tmp_path, {"庚": "壬"})

    assert folder.fold("甲丙庚惠") == "乙戊壬恵"
    with pytest.raises(ValueError, match="1 文字"):
        ItaijiFolder(additional={"甲乙": "丙"})


def test_additional_itaiji(service: AddressService) -> None:
    data = Path(__file__).parents[2] / "tests/fixtures/addresses"
    custom = AddressService(data, fold_itaiji=True, additional_itaiji={"貳": "二"})
    options = ParseOptions(split_remainder=True)

    result = custom.parse("東京都千代田区貳番町1-2", options)

    assert result is not None
    assert result.town is not None
    assert result.town.name == "二番町"


def test_koaza_only_town(service: AddressService) -> None:
    """大字の欄が空の行は、解析では町字として返すが、町字の一覧には含めない。"""
    result = service.parse("福井県福井市古海1-2", ParseOptions(split_remainder=True))

    assert result is not None
    assert result.town is not None
    assert (result.town.name, result.town.latitude, result.town.longitude) == ("古海", 36.2, 136.1)
    assert all(town.name != "古海" for town in service.get_towns("福井県", "福井市"))
