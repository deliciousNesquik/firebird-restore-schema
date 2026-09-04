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
