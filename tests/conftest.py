"""Fixtures shared by the suite."""

from __future__ import annotations

import re
from pathlib import Path

import pytest

_DEFINE = re.compile(r"^#define\s+(\w+)\s+(\d+)L", re.MULTILINE)


@pytest.fixture(scope="session")
def iberror_excerpt() -> dict[str, int]:
    """The upstream error codes, parsed from the excerpt checked in beside them."""
    text = (Path(__file__).parent / "data" / "iberror_excerpt.h").read_text()
    return {name: int(value) for name, value in _DEFINE.findall(text)}


@pytest.fixture(autouse=True)
def _reset_client_dialect():
    """``driver_config.db_defaults.sql_dialect`` is process-global (it is read when
    a connection is made), so a test that sets it must not leak into the next."""
    yield
    from firebird.driver import driver_config
    driver_config.db_defaults.sql_dialect.value = 3
