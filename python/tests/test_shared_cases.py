"""C# 版と共有するテストケース（tests/fixtures/cases.json）を検証する。"""

import json
from pathlib import Path
from typing import Any

import pytest

from ja_address import AddressService, ParseOptions

CASES = json.loads((Path(__file__).parents[2] / "tests/fixtures/cases.json").read_text(encoding="utf-8"))
DEFAULTS = {
    "town": None,
    "kyoto_street": None,
    "koaza": None,
    "street": None,
    "block": None,
    "remainder": "",
    "corrected": False,
    "offset": 0,
}


@pytest.mark.parametrize("case", CASES, ids=lambda c: c["input"] or "(空)")
def test_shared_cases(service: AddressService, folding_service: AddressService, case: dict[str, Any]) -> None:
    target = folding_service if case.get("service_fold_itaiji") else service

    outcome = target.parse_with_reason(case["input"], ParseOptions(**case.get("options", {})))

    assert outcome.failure_reason.value == case.get("failure", "None")
    result = outcome.result
    if "expected" not in case:
        assert result is None
        return
    assert result is not None
    assert {
        "prefecture": result.prefecture.name,
        "city": result.city.name,
        "town": result.town.name if result.town else None,
        **{name: getattr(result, name) for name in DEFAULTS if name != "town"},
    } == {**DEFAULTS, **case["expected"]}
