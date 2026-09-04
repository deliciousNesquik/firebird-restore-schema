"""What stops a run before the first statement, and what only warns."""

from __future__ import annotations

import pytest

from fb_restore.db import Target
from fb_restore.model import Plan
from fb_restore.preflight import ERROR, WARNING, inspect


def target(**kw) -> Target:
    return Target(dialect=kw.get("dialect", 3), charset=kw.get("charset", "UTF8"),
                  engine=kw.get("engine", 5.0), page_size=kw.get("page_size", 8192),
                  objects=tuple(kw.get("objects", ())))


def plan(dialect: int | None = 3, charset: str | None = "UTF8") -> Plan:
    return Plan((), dialect=dialect, charset=charset)


def levels(found) -> list[str]:
    return [item.level for item in found]


def text(found) -> str:
    return " | ".join(item.text for item in found)


def test_an_empty_target_that_matches_passes():
    found = inspect(plan(), target())
    assert not any(item.fatal for item in found)
    assert "the target is empty" in text(found)


def test_the_target_is_described_first():
    assert "Firebird 5.0" in inspect(plan(), target())[0].text


# ------------------------------------------------------------------ dialect

def test_a_lower_target_dialect_is_fatal():
    """Dialect 1 changes what double quotes and DATE mean: the DDL would not fail,
    it would succeed differently."""
    found = inspect(plan(dialect=3), target(dialect=1))
    assert ERROR in levels(found) and "cannot hold it" in text(found)


def test_force_downgrades_the_dialect_objection():
    found = inspect(plan(dialect=3), target(dialect=1), force=True)
    assert not any(item.fatal for item in found) and WARNING in levels(found)


def test_a_higher_target_dialect_only_warns():
    found = inspect(plan(dialect=1), target(dialect=3))
    assert not any(item.fatal for item in found) and WARNING in levels(found)


def test_an_input_that_says_nothing_about_the_dialect_is_not_second_guessed():
    assert not any(item.fatal for item in inspect(plan(dialect=None), target(dialect=1)))


# ------------------------------------------------------------------ charset

def test_a_charset_mismatch_only_ever_warns():
    """Restoring a WIN1251 dump into a UTF8 database is the most common deliberate
    migration there is; making it fatal would put --force in every command line."""
    found = inspect(plan(charset="WIN1251"), target(charset="UTF8"))
    assert not any(item.fatal for item in found)
    assert WARNING in levels(found) and "index key sizes" in text(found)


@pytest.mark.parametrize("wanted, have", [("UTF8", "UTF8"), ("utf8", "UTF8"), (None, "UTF8"),
                                          ("UTF8", "")])
def test_a_charset_that_matches_or_is_unknown_says_nothing(wanted, have):
    found = inspect(plan(charset=wanted), target(charset=have))
    assert not any("charset" in item.text and item.level == WARNING for item in found)


# ------------------------------------------------------------------ emptiness

def test_a_target_that_is_not_empty_stops_the_run():
    found = inspect(plan(), target(objects=[("table", "ACCOUNT")]))
    assert ERROR in levels(found)
    assert "already holds user objects" in text(found) and "table ACCOUNT" in text(found)


def test_force_turns_the_emptiness_objection_into_a_warning():
    found = inspect(plan(), target(objects=[("table", "ACCOUNT")]), force=True)
    assert not any(item.fatal for item in found)
    assert "keep their old definition" in text(found)


def test_a_long_list_of_existing_objects_is_cut():
    objects = [("table", f"T{i}") for i in range(9)]
    assert "…" in text(inspect(plan(), target(objects=objects)))
