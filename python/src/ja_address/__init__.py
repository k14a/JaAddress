"""日本の住所を都道府県・市区町村・町字・丁目・番地に分けて正規化する。"""

from ja_address._itaiji import ItaijiFolder
from ja_address._models import City, FailureReason, ParseOptions, ParseOutcome, ParseResult, Prefecture, Town
from ja_address._service import AddressService

__all__ = [
    "AddressService",
    "City",
    "FailureReason",
    "ItaijiFolder",
    "ParseOptions",
    "ParseOutcome",
    "ParseResult",
    "Prefecture",
    "Town",
]
