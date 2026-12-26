"""解析の設定と結果。"""

from dataclasses import dataclass
from enum import Enum


@dataclass(frozen=True, slots=True)
class Prefecture:
    """都道府県。"""

    code: int
    name: str
    latitude: float
    longitude: float


@dataclass(frozen=True, slots=True)
class City:
    """市区町村。政令指定都市の区は区ごとに 1 件となる。"""

    code: int
    """全国地方公共団体コード（6 桁、検査数字を含む）。例: 131016（千代田区）"""
    prefecture_name: str
    name: str
    """市区町村の完全名（郡名・区名を含む）。例: "泉南郡熊取町"、"大阪市北区" """
    county: str | None
    """郡名。郡に属する町村の場合のみ。例: "泉南郡" """
    ward: str | None
    """政令指定都市の区名。区の場合のみ。例: "北区" """
    latitude: float
    longitude: float


@dataclass(frozen=True, slots=True)
class Town:
    """町字（大字・町・丁目の前までの名前）。"""

    prefecture_name: str
    city_name: str
    name: str
    latitude: float | None
    longitude: float | None


@dataclass(frozen=True, slots=True)
class ParseOptions:
    """解析の設定。"""

    split_remainder: bool = False
    """町字・丁目・番地まで分解する。"""
    normalize_number: bool = True
    """全角数字・ハイフン類を半角に変換してから解析する。"""
    best_effort: bool = False
    """文字列の途中にある住所も探す。見つけた位置は ParseResult.offset に入る。"""
    normalize_oaza: bool = True
    """「大字」を省略した入力を、データ上の表記（大字○○）に照合する。"""
    fold_itaiji: bool | None = None
    """異体字を畳み込むか。None は AddressService の設定に従う。False で無効にできる。"""


@dataclass(frozen=True, slots=True)
class ParseResult:
    """住所の解析結果。"""

    prefecture: Prefecture
    city: City
    town: Town | None = None
    """町字（split_remainder=True のときだけ）。"""
    kyoto_street: str | None = None
    """京都市の通り名（町字の前に書かれていた場合）。例: "烏丸通四条下る" """
    koaza: str | None = None
    """小字・地番の冠称。例: "字大地内"、"甲" """
    street: str | None = None
    """丁目。例: "1丁目" """
    block: str | None = None
    """番地。例: "2-3" """
    remainder: str = ""
    """分解できなかった残りの文字列（建物名など）。"""
    corrected: bool = False
    """郡名・市名・区名などの省略を補正した場合 True。"""
    offset: int = 0
    """best_effort=True のとき、入力の中で住所が始まった位置。"""


class FailureReason(Enum):
    """解析できなかった理由。"""

    NONE = "None"
    PREFECTURE_NOT_FOUND = "PrefectureNotFound"
    CITY_NOT_FOUND = "CityNotFound"


@dataclass(frozen=True, slots=True)
class ParseOutcome:
    """解析結果と、解析できなかった場合の理由。"""

    result: ParseResult | None
    failure_reason: FailureReason
