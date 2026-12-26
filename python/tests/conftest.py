from pathlib import Path

import pytest

from ja_address import AddressService

FIXTURES = Path(__file__).parents[2] / "tests/fixtures"


@pytest.fixture(scope="session")
def service() -> AddressService:
    return AddressService(FIXTURES / "addresses")


@pytest.fixture(scope="session")
def folding_service() -> AddressService:
    return AddressService(FIXTURES / "addresses", fold_itaiji=True)
