"""住所の解析。C# 版の AddressService を正とし、同じ入力に同じ結果を返す。"""

import json
import logging
import re
from collections.abc import Iterable, Mapping
from dataclasses import replace
from pathlib import Path
from typing import Any, NamedTuple

from ja_address._itaiji import ItaijiFolder
from ja_address._models import City, FailureReason, ParseOptions, ParseOutcome, ParseResult, Prefecture, Town
from ja_address._text import (
    Chome,
    StreetBlock,
    contains_numeral,
    fold_characters,
    name_variants,
    normalize_number,
    split_street_block,
)

logger = logging.getLogger("ja_address")

# 慣習として町村名の前に書かれる島名（都道府県, 島名, 町村名）。辞書には島名がない
_ISLAND_NAMES = (("東京都", "八丈島", "八丈町"), ("東京都", "三宅島", "三宅村"))

_KYOTO_DIRECTION = re.compile("(?<=.)(?:上る|上ル|上がる|下る|下ル|下がる|[東西南北]入る|[東西南北]入ル|[東西南北]入)")
_KYOTO_STREET_CHOME = re.compile("^(?:[0-9]+|[一二三四五六七八九十]+)丁目")
_EXPLICIT_KOAZA = re.compile(r"^字[^0-9\-\s　]+?(?=[0-9]|第[0-9]+(?:号[0-9]+)?番)")
_LOT_PREFIX = re.compile("^([甲乙丙丁戊己庚辛壬癸]|[ァ-ヴ]部?)の?(?=[0-9])")
# 小字だけの行の名前や、「大字」「字」を外して一致した町字のあとに続くもの：
# 住所の終わり、番地、漢数字の丁目、「字」で始まる小字、地番の冠称
_AFTER_TOWN_NAME = re.compile(
    r"(?:\Z|第?[0-9]|[一二三四五六七八九十]+丁目|字|(?:[甲乙丙丁戊己庚辛壬癸]|[ァ-ヴ]部?)の?[0-9])"
)


class _Candidate(NamedTuple):
    """照合する表記と、一致したときに入力から消費する文字数。"""

    text: str
    consumed: int
    needs_oaza: bool
    town: Town


class _TownIndex:
    """1 つの市区町村の町字を、先頭の文字で引けるようにしたもの。"""

    def __init__(self, towns: Iterable[Town], folder: ItaijiFolder | None) -> None:
        self._by_first: dict[str, list[_Candidate]] = {}
        for town in sorted(towns, key=lambda t: -len(t.name)):
            for variant in name_variants(town.name):
                folded = _fold(variant, folder)
                self._add(_Candidate(folded, len(variant), False, town))
                if len(folded) > 2 and folded.startswith("大字"):
                    self._add(_Candidate(folded[2:], len(variant) - 2, True, town))

    def _add(self, candidate: _Candidate) -> None:
        self._by_first.setdefault(candidate.text[0], []).append(candidate)

    def find(self, value: str, normalize_oaza: bool) -> tuple[Town | None, int]:
        """先頭に一致する町字のうち、消費する文字数が最長のものを返す。同じなら、辞書の名前が長いものを優先する。"""
        best: Town | None = None
        best_consumed = 0
        for text, consumed, needs_oaza, town in self._by_first.get(value[:1], ()):
            if consumed <= best_consumed or (needs_oaza and not normalize_oaza) or not value.startswith(text):
                continue
            # "N丁" で終わる町字が "N丁目" の途中まで一致した場合は採用しない
            if text.endswith("丁") and value[consumed : consumed + 1] == "目":
                continue
            best, best_consumed = town, consumed
        return best, best_consumed


class _KoazaOnlyIndex:
    """1 つの市区町村の、大字の欄が空で小字だけに名前がある行を、先頭の文字で引けるようにしたもの。

    実在する大字の一部がこの形になっているため、通常の町字が見つからないときに町字として使う。
    """

    def __init__(self, towns: Iterable[Town], folder: ItaijiFolder | None) -> None:
        self._by_first: dict[str, list[tuple[str, Town]]] = {}
        for town in towns:
            for variant in name_variants(town.name):
                text = _fold(variant[1:] if len(variant) > 1 and variant[0] == "字" else variant, folder)
                self._by_first.setdefault(text[0], []).append((text, town))

    def find(self, value: str) -> tuple[Town | None, int]:
        """先頭に一致する名前のうち最長のものを返す。

        本来の小字と見分ける印がなく、短い名前が別の地名の先頭に偶然一致しうるため、直後に丁目・番地・小字が続くか
        住所がそこで終わる場合だけ採用する。先頭の「大字」「字」の有無は問わない。
        """
        start = _oaza_prefix_length(value)
        best: Town | None = None
        best_length = 0
        for text, town in self._by_first.get(value[start : start + 1], ()):
            if (
                len(text) > best_length
                and value.startswith(text, start)
                and _AFTER_TOWN_NAME.match(value, start + len(text))
            ):
                best, best_length = town, len(text)
        return best, start + best_length


class _TownDetail(NamedTuple):
    """町字の丁目と小字。"""

    chomes: list[Chome]
    chome_numbers: frozenset[int]
    koazas: list[str]


_NO_DETAIL = _TownDetail([], frozenset(), [])


class _Entry(NamedTuple):
    """辞書の町字の行。"""

    oaza_cho: str | None
    chome: Chome
    koaza: str | None
    point: list[float] | None


def _fold(value: str, folder: ItaijiFolder | None) -> str:
    return fold_characters(value if folder is None else folder.fold(value))


class AddressService:
    """住所の解析と、住所データ（都道府県・市区町村・町字）の参照。

    データは必要になったときに読み、以降はメモリに持つ。1 つを作って使い回す。
    """

    def __init__(
        self,
        data_directory: str | Path,
        *,
        fold_itaiji: bool = False,
        itaiji_map_path: str | Path | None = None,
        additional_itaiji: Mapping[str, str] | None = None,
    ) -> None:
        self._data_directory = Path(data_directory)
        self._folder = ItaijiFolder(itaiji_map_path, data_directory, additional_itaiji) if fold_itaiji else None
        self._root: list[dict[str, Any]] | None = None
        self._prefectures: list[Prefecture] | None = None
        self._cities: dict[str, list[City]] = {}
        self._entries: dict[tuple[str, str], list[_Entry]] = {}
        self._towns: dict[tuple[str, str], list[Town]] = {}
        # 照合用の索引。キーの bool は異体字を畳み込んだか
        self._city_keys: dict[tuple[str, bool], tuple[list[tuple[str, City]], ...]] = {}
        self._town_indexes: dict[tuple[str, str, bool], _TownIndex] = {}
        self._koaza_only_indexes: dict[tuple[str, str, bool], _KoazaOnlyIndex] = {}
        self._reverse_indexes: dict[tuple[str, bool], dict[str, tuple[int, City, Town]]] = {}
        self._details: dict[tuple[str, str, bool], dict[str, _TownDetail]] = {}
        self._koaza_keys: dict[tuple[str, str, str, bool, bool], list[tuple[str, str]]] = {}

    # ---- 住所データの参照 ----

    def get_prefectures(self) -> list[Prefecture]:
        """すべての都道府県を返す。"""
        if self._prefectures is None:
            self._prefectures = [
                Prefecture(p["code"], p["pref"], *_latitude_longitude(p.get("point"))) for p in self._load_root()
            ]
        return list(self._prefectures)

    def get_cities(self, prefecture_name: str) -> list[City]:
        """都道府県に属する市区町村を返す。都道府県がデータになければ ValueError。"""
        return list(self._get_cities(prefecture_name))

    def get_towns(self, prefecture_name: str, city_name: str) -> list[Town]:
        """市区町村に属する町字を返す。政令指定都市名（区なし）や郡名を指定すると、配下の区・町村の町字をまとめて返す。"""
        return list(self._get_towns(prefecture_name, city_name))

    # ---- 解析 ----

    def parse(self, address: str, options: ParseOptions | None = None) -> ParseResult | None:
        """住所を解析する。都道府県か市区町村を特定できなければ None。"""
        return self.parse_with_reason(address, options).result

    def parse_with_reason(self, address: str, options: ParseOptions | None = None) -> ParseOutcome:
        """parse と同じ解析を行い、解析できなかった場合はその理由も返す。"""
        options = options or ParseOptions()
        folder = None if options.fold_itaiji is False else self._folder
        value = _fold(normalize_number(address) if options.normalize_number else address, folder)
        self.get_prefectures()
        names = [(_fold(p.name, folder), p) for p in self._prefectures or ()]

        if not options.best_effort:
            prefecture = next((p for name, p in names if value.startswith(name)), None)
            if prefecture is None:
                return ParseOutcome(None, FailureReason.PREFECTURE_NOT_FOUND)
            result = self._parse_from(value, prefecture, options, folder)
            return ParseOutcome(result, FailureReason.NONE if result else FailureReason.CITY_NOT_FOUND)

        # 都道府県名が出てくるすべての位置から解析し、最も詳しく取れた結果を採用する（同じなら前にあるもの）
        occurrences = sorted(
            ((m.start(), p) for name, p in names if name for m in re.finditer(re.escape(name), value)),
            key=lambda o: o[0],
        )
        if not occurrences:
            return ParseOutcome(None, FailureReason.PREFECTURE_NOT_FOUND)
        best: ParseResult | None = None
        for offset, prefecture in occurrences:
            candidate = self._parse_from(value[offset:], prefecture, options, folder)
            if candidate is not None and (best is None or _completeness(candidate) > _completeness(best)):
                best = replace(candidate, offset=offset)
        return ParseOutcome(best, FailureReason.NONE if best else FailureReason.CITY_NOT_FOUND)

    def _parse_from(
        self, text: str, prefecture: Prefecture, options: ParseOptions, folder: ItaijiFolder | None
    ) -> ParseResult | None:
        rest = text[len(prefecture.name) :]

        # 島名のあとに町村名が続けば島名を読み飛ばし、町村名がなければ島名を町村名に置き換えて補正として扱う
        corrected = False
        for island_prefecture, island, island_city in _ISLAND_NAMES:
            if prefecture.name == island_prefecture and rest.startswith(_fold(island, folder)):
                rest = rest[len(island) :]
                if not rest.startswith(_fold(island_city, folder)):
                    rest = _fold(island_city, folder) + rest
                    corrected = True
                break

        # 市区町村。一致しなければ、区名のみ → 郡名の省略 → 市区町村名の省略（町字からの逆引き）の順に補正する
        city: City | None = None
        town: Town | None = None
        consumed = 0
        for stage, keys in enumerate(self._get_city_keys(prefecture.name, folder)):
            match = next(((key, c) for key, c in keys if rest.startswith(key)), None)
            if match is not None:
                consumed, city = len(match[0]), match[1]
                corrected = corrected or stage > 0
                break
        if city is None:
            found = self._find_city_by_town(prefecture.name, rest, folder)
            if found is None:
                return None
            city, town = found
            corrected = True

        rest = rest[consumed:]
        result = ParseResult(prefecture, city, remainder=rest, corrected=corrected)
        if not options.split_remainder:
            return result

        kyoto_street: str | None = None
        if town is not None:
            consumed = len(town.name)
        else:
            index = self._get_town_index(prefecture.name, city.name, folder)
            if city.name.startswith("京都市"):
                town, consumed, kyoto_street = _find_town_after_kyoto_street(rest, index, options.normalize_oaza)
            if town is None:
                town, consumed = index.find(rest, options.normalize_oaza)
            if town is None:
                town, consumed = self._get_koaza_only_index(prefecture.name, city.name, folder).find(rest)
            if town is None:
                town, consumed = _find_town_without_prefix(rest, index, options.normalize_oaza)
            if town is None:
                return result
        rest = rest[consumed:]

        # 町名が続けて重複している場合（"西新宿西新宿1丁目…"）は、重複を読み飛ばす
        folded_town = _fold(town.name, folder)
        if len(folded_town) >= 2:
            while rest.startswith(folded_town):
                rest = rest[len(folded_town) :]

        # 辞書では "町" の付かない町字を "町" 付きで書いた住所（辞書 "中里" ↔ 入力 "中里町1-2"）
        if re.match("町[0-9]", rest) and not town.name.endswith("町"):
            rest = rest[1:]

        detail = self._get_details(prefecture.name, city.name, folder).get(folded_town, _NO_DETAIL)
        parts = split_street_block(rest, detail.chomes, detail.chome_numbers)
        koaza: str | None = None
        after_koaza = rest
        found_koaza = self._find_koaza(rest, prefecture.name, city.name, folded_town, detail, options, folder)
        accepted = _accept_koaza(rest, parts, found_koaza)
        if accepted is not None:
            koaza, after_koaza, parts = accepted

        return replace(
            result,
            town=town,
            kyoto_street=kyoto_street,
            koaza=koaza,
            street=parts.street or None,
            block=parts.block or None,
            remainder=parts.tail if parts.street or parts.block else after_koaza,
        )

    def _find_koaza(
        self,
        value: str,
        prefecture_name: str,
        city_name: str,
        folded_town: str,
        detail: _TownDetail,
        options: ParseOptions,
        folder: ItaijiFolder | None,
    ) -> tuple[str, int] | None:
        """先頭に一致する辞書の小字を、「字」の有無を問わず探す。消費する文字数が最長のものを選ぶ。"""
        if not detail.koazas:
            return None
        key = (prefecture_name, city_name, folded_town, folder is not None, options.normalize_number)
        keys = self._koaza_keys.get(key)
        if keys is None:
            keys = []
            for name in sorted(detail.koazas, key=lambda n: -len(n)):
                for variant in name_variants(name):
                    text = _fold(normalize_number(variant) if options.normalize_number else variant, folder)
                    keys.append((text, name))
                    if not text.startswith("字"):
                        keys.append(("字" + text, name))
                    elif len(text) > 1:
                        keys.append((text[1:], name))
            self._koaza_keys[key] = keys
        best: tuple[str, int] | None = None
        for text, name in keys:
            if value.startswith(text) and (best is None or len(text) > best[1]):
                best = (name, len(text))
        return best

    def _find_city_by_town(
        self, prefecture_name: str, value: str, folder: ItaijiFolder | None
    ) -> tuple[City, Town] | None:
        """町字から市区町村を逆引きする。1 文字の町字は使わない。名前の長い市区町村、次に名前の長い町字を優先する。"""
        key = (prefecture_name, folder is not None)
        index = self._reverse_indexes.get(key)
        if index is None:
            index = {}
            for rank, city in enumerate(sorted(self._get_cities(prefecture_name), key=lambda c: -len(c.name))):
                for town in self._get_towns(prefecture_name, city.name):
                    if len(town.name) >= 2:
                        index.setdefault(_fold(town.name, folder), (rank, city, town))
            self._reverse_indexes[key] = index
        matches = [index[value[:n]] for n in range(2, len(value) + 1) if value[:n] in index]
        if not matches:
            return None
        _, city, town = min(matches, key=lambda m: (m[0], -len(m[2].name)))
        return city, town

    # ---- データの読み込みと索引 ----

    def _load_root(self) -> list[dict[str, Any]]:
        if self._root is None:
            path = self._data_directory / "ja.json"
            self._root = json.loads(path.read_text(encoding="utf-8"))["data"]
        return self._root

    def _get_cities(self, prefecture_name: str) -> list[City]:
        cities = self._cities.get(prefecture_name)
        if cities is None:
            row = next((p for p in self._load_root() if p["pref"] == prefecture_name), None)
            if row is None:
                raise ValueError(f"都道府県が見つかりません: {prefecture_name}")
            cities = [
                City(
                    c["code"],
                    prefecture_name,
                    _city_name(c),
                    c.get("county"),
                    c.get("ward"),
                    *_latitude_longitude(c.get("point")),
                )
                for c in row["cities"]
            ]
            self._cities[prefecture_name] = cities
        return cities

    def _get_entries(self, prefecture_name: str, city_name: str) -> list[_Entry]:
        key = (prefecture_name, city_name)
        entries = self._entries.get(key)
        if entries is None:
            path = self._data_directory / "ja" / prefecture_name / f"{city_name}.json"
            entries = []
            if path.is_file():
                entries = [
                    _Entry(r.get("oaza_cho"), Chome(r.get("chome"), r.get("chome_n")), r.get("koaza"), r.get("point"))
                    for r in json.loads(path.read_text(encoding="utf-8"))["data"]
                ]
            else:
                logger.warning("町字データが見つかりません: %s", path)
            self._entries[key] = entries
        return entries

    def _get_towns(self, prefecture_name: str, city_name: str) -> list[Town]:
        key = (prefecture_name, city_name)
        towns = self._towns.get(key)
        if towns is None:
            by_name: dict[str, Town] = {}
            entries = self._get_entries(prefecture_name, city_name)
            for entry in entries:
                if entry.oaza_cho and entry.oaza_cho not in by_name:
                    by_name[entry.oaza_cho] = _to_town(prefecture_name, city_name, entry.oaza_cho, entry.point)
            towns = list(by_name.values())
            if not entries:
                # 政令指定都市名（区なし）、なければ郡名として、配下の市区町村の町字をまとめる
                root = next((p for p in self._load_root() if p["pref"] == prefecture_name), None)
                cities = root["cities"] if root else []
                children = [c for c in cities if c["city"] == city_name and c.get("ward") is not None]
                children = children or [c for c in cities if c.get("county") == city_name]
                towns = [t for c in children for t in self._get_towns(prefecture_name, _city_name(c))]
            self._towns[key] = towns
        return towns

    def _get_city_keys(self, prefecture_name: str, folder: ItaijiFolder | None) -> tuple[list[tuple[str, City]], ...]:
        """市区町村の照合に使う表記（完全名、区名のみ、郡名を除いた名前）。それぞれ長い順。"""
        key = (prefecture_name, folder is not None)
        keys = self._city_keys.get(key)
        if keys is None:
            cities = self._get_cities(prefecture_name)
            stages = (
                [(c.name, c) for c in cities],
                [(c.ward, c) for c in cities if c.ward is not None],
                [(c.name[len(c.county) :], c) for c in cities if c.county is not None],
            )
            keys = tuple([(_fold(n, folder), c) for n, c in sorted(s, key=lambda x: -len(x[0]))] for s in stages)
            self._city_keys[key] = keys
        return keys

    def _get_town_index(self, prefecture_name: str, city_name: str, folder: ItaijiFolder | None) -> _TownIndex:
        key = (prefecture_name, city_name, folder is not None)
        index = self._town_indexes.get(key)
        if index is None:
            index = self._town_indexes[key] = _TownIndex(self._get_towns(prefecture_name, city_name), folder)
        return index

    def _get_koaza_only_index(
        self, prefecture_name: str, city_name: str, folder: ItaijiFolder | None
    ) -> _KoazaOnlyIndex:
        key = (prefecture_name, city_name, folder is not None)
        index = self._koaza_only_indexes.get(key)
        if index is None:
            entries = self._get_entries(prefecture_name, city_name)
            towns = [
                _to_town(prefecture_name, city_name, e.koaza, e.point) for e in entries if not e.oaza_cho and e.koaza
            ]
            index = self._koaza_only_indexes[key] = _KoazaOnlyIndex(towns, folder)
        return index

    def _get_details(self, prefecture_name: str, city_name: str, folder: ItaijiFolder | None) -> dict[str, _TownDetail]:
        """畳み込んだ町字名 → 丁目と小字。ヶ・ケ違い等で重複している町字は、丁目・小字をまとめる。"""
        key = (prefecture_name, city_name, folder is not None)
        details = self._details.get(key)
        if details is None:
            rows: dict[str, list[_Entry]] = {}
            for entry in self._get_entries(prefecture_name, city_name):
                if entry.oaza_cho:
                    rows.setdefault(_fold(entry.oaza_cho, folder), []).append(entry)
            details = {
                name: _TownDetail(
                    [e.chome for e in entries],
                    frozenset(e.chome.number for e in entries if e.chome.number is not None),
                    list(dict.fromkeys(e.koaza for e in entries if e.koaza)),
                )
                for name, entries in rows.items()
            }
            self._details[key] = details
        return details


def _city_name(row: dict[str, Any]) -> str:
    city: str = row["city"]
    if row.get("ward") is not None:
        return f"{city}{row['ward']}"
    return f"{row.get('county') or ''}{city}"


def _to_town(prefecture_name: str, city_name: str, name: str, point: list[float] | None) -> Town:
    point = point or []
    return Town(
        prefecture_name,
        city_name,
        name,
        point[1] if len(point) > 1 else None,
        point[0] if point else None,
    )


def _latitude_longitude(point: list[float] | None) -> tuple[float, float]:
    """データの座標は経度・緯度の順。"""
    point = point or []
    return (point[1] if len(point) > 1 else 0.0, point[0] if point else 0.0)


def _completeness(result: ParseResult) -> int:
    if result.town is None:
        return 1
    return 2 if result.street is None and result.block is None else 3


def _oaza_prefix_length(value: str) -> int:
    """先頭の「大字」「字」の文字数。なければ 0。"""
    return 2 if value.startswith("大字") else 1 if value.startswith("字") else 0


def _find_town_without_prefix(value: str, index: _TownIndex, normalize_oaza: bool) -> tuple[Town | None, int]:
    """入力の先頭の「大字」「字」を外して町字を探す（入力 "大字○○" ↔ 辞書 "○○"）。

    ほかの方法で町字が見つからないときに使う。名前の途中までの一致（"大字松本新田" の "松本"）を避けるため、
    小字だけの行と同じく、直後に丁目・番地・小字が続くか住所がそこで終わる場合だけ採用する。
    """
    start = _oaza_prefix_length(value)
    if start == 0:
        return None, 0
    town, consumed = index.find(value[start:], normalize_oaza)
    if town is None or not _AFTER_TOWN_NAME.match(value, start + consumed):
        return None, 0
    return town, start + consumed


def _find_town_after_kyoto_street(
    value: str, index: _TownIndex, normalize_oaza: bool
) -> tuple[Town | None, int, str | None]:
    """京都市の通り名（"烏丸通四条下る" 等）を読み飛ばして、その後ろの町字を探す。

    方向（上る・下る・西入・東入 等）が複数ある場合は、後ろのものから順に、直後に町字が続くものを採用する。
    """
    for direction in reversed(list(_KYOTO_DIRECTION.finditer(value))):
        # 方向の後ろに、通りの側の丁目が付くことがある（"大和大路通四条下る四丁目小松町"）
        start = direction.end()
        chome = _KYOTO_STREET_CHOME.match(value[start:])
        for begin in (start, start + (chome.end() if chome else 0)):
            town, consumed = index.find(value[begin:], normalize_oaza)
            if town is not None:
                return town, begin + consumed, value[:begin]
    return None, 0, None


def _accept_koaza(value: str, parts: StreetBlock, found: tuple[str, int] | None) -> tuple[str, str, StreetBlock] | None:
    """町字のあとの小字を採用するか決め、（小字, 小字の後ろ, 小字の後ろの丁目・番地）を返す。

    小字のある地域に丁目はないため、小字の後ろの "1-3" は丁目の省略形と読まない。
    """

    def split(consumed: int) -> tuple[str, StreetBlock]:
        rest = value[consumed:]
        return rest, split_street_block(rest, (), ())

    dictionary: tuple[str, str, StreetBlock] | None = None
    followed_by_block = False
    if found is not None:
        rest, rest_parts = split(found[1])
        dictionary = (found[0], rest, rest_parts)
        followed_by_block = not rest or bool(rest_parts.street or rest_parts.block)

    # 数字を含む辞書の小字（"十一丁目北"・"１４地割"）は、丁目・番地として読むより優先する
    prefer_numbered = found is not None and followed_by_block and contains_numeral(found[0])
    if (parts.street or parts.block) and not prefer_numbered:
        return None

    # 1. 辞書の小字で、直後に丁目・番地が続くか住所がそこで終わるもの
    if dictionary is not None and followed_by_block:
        return dictionary
    # 2. 辞書にない "字○○" で、直後に数字が続くもの
    if match := _EXPLICIT_KOAZA.match(value):
        return (match[0], *split(match.end()))
    # 3. 地番の冠称（"甲680"・"イ部42"・"ヘの6"）で、直後に数字が続くもの
    if match := _LOT_PREFIX.match(value):
        return (match[1], *split(match.end()))
    # 4. 「字」で始まる辞書の小字（直後が建物名等でも採用する）
    if dictionary is not None and value.startswith("字"):
        return dictionary[0], dictionary[1], StreetBlock("", "", dictionary[1])
    return None
