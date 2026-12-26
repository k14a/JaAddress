"""数字・番地の文字列処理。C# 版の AddressService の同名の処理と揃える。"""

import re
import unicodedata
from collections.abc import Collection, Sequence
from functools import cache
from typing import NamedTuple

_WIDTH_TABLE = str.maketrans("０１２３４５６７８９－―‐–−", "0123456789-----")
_PROLONGED_AS_HYPHEN = re.compile("(?<=[0-9目番地号])ー(?=[0-9])")


def _create_character_folds() -> dict[str, str]:
    folds = dict.fromkeys("ヶヵゖ", "ケ")
    for code in range(0xF900, 0xFB00):
        normalized = unicodedata.normalize("NFC", chr(code))
        # 変換先が BMP の外の文字は、C# 版で 2 文字になるため対象にしない
        if normalized != chr(code) and normalized <= "\uffff":
            folds[chr(code)] = normalized
    return folds


_CHARACTER_FOLDS = str.maketrans(_create_character_folds())

_NUMERAL = re.compile("[〇一二三四五六七八九十百千0-9０-９]")
_NUMERAL_RUN = re.compile("[〇一二三四五六七八九十百千0-9０-９]+(?=.)")
_DIGITS = {
    c: i for chars in ("0123456789", "０１２３４５６７８９", "〇一二三四五六七八九") for i, c in enumerate(chars)
}
_UNITS = {"十": 10, "百": 100, "千": 1000}

_HYPHENS = "-－−ー"
_EXPLICIT_CHOME = re.compile("^([0-9]+丁目)(.*)$")
_BARE_CHOME = re.compile("^([0-9]+)[-－−ー](.*)$")
_BLOCK = re.compile("^([0-9]+(?:[-－−ー][0-9]+)*)(.*)$")
_BRANCH = re.compile("^[0-9]+(?:-[0-9]+)*(?:[のノ][0-9]+(?![0-9階FＦ]))+")
_BLOCK_REWRITES = (
    # "第N号M番地" → "N-M番地"（福井県に多い）、"第N番地" → "N番地"
    (re.compile("^第([0-9]+)号(?=[0-9]+(?:-[0-9]+)*番)"), r"\1-"),
    (re.compile("^第(?=[0-9]+番)"), ""),
    # "N番(地?)M号?" → "N-M"
    (re.compile("^([0-9]+(?:-[0-9]+)*)番地?([0-9]+)号?"), r"\1-\2"),
    # "N番(地?)" → "N"
    (re.compile("^([0-9]+(?:-[0-9]+)*)番地?(?![0-9])"), r"\1"),
)


def normalize_number(value: str) -> str:
    """全角数字・ハイフン類を半角にする。長音は、番地の区切りの代わりに書かれたものだけをハイフンにする。"""
    return _PROLONGED_AS_HYPHEN.sub("-", value.translate(_WIDTH_TABLE))


def fold_characters(value: str) -> str:
    """異体字マップの設定によらず、同じ字として扱う文字を畳み込む。

    小書きのヶ・ヵ・ゖ はケに、CJK 互換漢字は Unicode で同じ字とされる通常の漢字にする（U+FA10 → "塚"）。
    """
    return value.translate(_CHARACTER_FOLDS)


def contains_numeral(value: str) -> bool:
    return _NUMERAL.search(value) is not None


def parse_numeral(value: str) -> int:
    """漢数字または全角・半角数字の並びを数値にする（"十一" → 11、"二〇" → 20、"１４" → 14）。"""
    total = current = 0
    for char in value:
        if char in _UNITS:
            total += (current or 1) * _UNITS[char]
            current = 0
        else:
            current = current * 10 + _DIGITS[char]
    return total + current


@cache
def name_variants(name: str) -> tuple[str, ...]:
    """照合に使う表記：辞書の表記と、末尾以外の漢数字・全角数字を算用数字にした表記（異なる場合のみ）。"""
    variant = _NUMERAL_RUN.sub(lambda m: str(parse_numeral(m[0])), name)
    return (name,) if variant == name else (name, variant)


class Chome(NamedTuple):
    """辞書の丁目。"""

    name: str | None
    number: int | None


class StreetBlock(NamedTuple):
    street: str
    block: str
    tail: str


def split_street_block(value: str, chomes: Sequence[Chome], numbers: Collection[int]) -> StreetBlock:
    """ "1丁目2-3建物名" や "3-2-1建物名" を、丁目・番地・残りに分ける。

    chomes は町字の辞書の丁目、numbers はその丁目番号。丁目の省略形（"3-2-1"）は、番号が辞書にあるときだけ丁目と読む。
    """
    street, rest = "", value
    if match := _EXPLICIT_CHOME.match(value):
        street, rest = match[1], match[2].lstrip(_HYPHENS)
    elif numbers:
        if match := _BARE_CHOME.match(value):
            if int(match[1]) in numbers:
                street, rest = match[1] + "丁目", match[2]
        else:
            named = sorted((c for c in chomes if c.name is not None), key=lambda c: -len(c.name or ""))
            for name, number in named:
                if name is not None and value.startswith(name):
                    street = name if number is None else f"{number}丁目"
                    rest = value[len(name) :].lstrip(_HYPHENS)
                    break

    if not rest:
        return StreetBlock(street, "", "")

    block = rest
    for pattern, replacement in _BLOCK_REWRITES:
        block = pattern.sub(replacement, block)
    # 枝番の "の"（"5番地の1"）→ "5-1"。"5番地の2階" のような階数は対象にしない
    block = _BRANCH.sub(lambda m: re.sub("[のノ]", "-", m[0]), block)
    if match := _BLOCK.match(block):
        return StreetBlock(street, match[1], match[2].lstrip(_HYPHENS).strip(" 　"))
    return StreetBlock(street, "", rest)
