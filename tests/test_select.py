"""Applying part of a tree: what a name matches, and what it does not."""

from __future__ import annotations

import pytest

from fb_restore import plan as planner
from fb_restore import select
from fb_restore.model import Phase
from fb_restore.source import Input, Source


def tree(*files: tuple[str, str, str]) -> Input:
    """(path, category, text) triples, as source.read would produce them."""
    sources = [Source(path, text, category, database=path == "DATABASE.sql")
               for path, category, text in files]
    return Input(sources, tree=True)


ACCOUNT = ("07_TABLES/ACCOUNT.sql", "table",
           "CREATE TABLE ACCOUNT (\n  ID INTEGER\n);\n\n"
           "ALTER TABLE ACCOUNT ADD CONSTRAINT PK_A\n  PRIMARY KEY (ID);\n\n"
           "COMMENT ON TABLE ACCOUNT IS 'accounts';\n\n"
           "GRANT SELECT ON ACCOUNT TO USER JOE;\n")
CUSTOMER = ("07_TABLES/CUSTOMER.sql", "table", "CREATE TABLE CUSTOMER (\n  ID INTEGER\n);\n")
VIEW = ("10_VIEWS/ACCOUNT.sql", "view",
        "CREATE OR ALTER VIEW ACCOUNT (ID)\n   AS\n     SELECT ID FROM ACCOUNT;\n")
DATABASE = ("DATABASE.sql", "",
            "SET SQL DIALECT 3;\n\n-- Default character set: UTF8\n\n"
            "COMMENT ON DATABASE IS 'the database';\n\n"
            "GRANT CREATE TABLE TO USER JOE;\n")


def build(inp: Input, **kw):
    return planner.build(inp, **kw)


def names_of(built) -> list[str]:
    return [p.name for p in built.statements if p.name]


def texts(built) -> list[str]:
    return [p.stmt.text for p in built.statements]


# ------------------------------------------------------------------ what a name selects

def test_a_name_selects_the_whole_file_it_is_defined_in():
    """A file is the complete object: its constraints, comment and grants come too."""
    built = build(tree(ACCOUNT, CUSTOMER), names=["ACCOUNT"])
    assert [p.phase for p in built.statements] == [Phase.TABLE, Phase.KEY, Phase.COMMENT,
                                                   Phase.GRANT]
    assert "CUSTOMER" not in " ".join(texts(built))


def test_matching_ignores_case():
    # Three of the four statements name the object; a GRANT names no object at all,
    # which is exactly why selecting from a script is refused.
    assert names_of(build(tree(ACCOUNT), names=["account"])) == ["ACCOUNT"] * 3


def test_a_name_in_several_categories_selects_all_of_them(capsys):
    built = build(tree(ACCOUNT, VIEW), names=["ACCOUNT"])
    assert {p.kind for p in built.statements if p.kind in ("table", "view")} == {"table", "view"}
    assert "matched several categories: table, view" in capsys.readouterr().err


def test_type_narrows_the_selection():
    built = build(tree(ACCOUNT, VIEW), names=["ACCOUNT"], type_key="view")
    assert [p.kind for p in built.statements] == ["view"]


def test_a_name_that_is_not_there_is_reported(capsys):
    built = build(tree(ACCOUNT), names=["ACCOUNT", "NOPE"])
    assert built.missing == ("NOPE",)
    assert "not found in the tree: NOPE" in capsys.readouterr().err


def test_selecting_warns_that_references_outward_will_fail(capsys):
    build(tree(ACCOUNT), names=["ACCOUNT"])
    assert "cannot be satisfied" in capsys.readouterr().err


# ------------------------------------------------------------------ the lossy file name

_MANGLED = ("07_TABLES/A_B.sql", "table", 'CREATE TABLE "A/B" (\n  ID INTEGER\n);\n')


def test_the_real_name_wins_over_the_file_name():
    """safe_component turned A/B into A_B on the way out; the DDL still has the truth."""
    built = build(tree(_MANGLED), names=["A/B"])
    assert names_of(built) == ["A/B"]


def test_the_file_name_still_matches_but_says_so(capsys):
    """It is what a reader of the tree would type, so it selects — with a warning
    naming the object actually defined there."""
    built = build(tree(_MANGLED), names=["A_B"])
    assert names_of(built) == ["A/B"]
    err = capsys.readouterr().err
    assert "by file name" in err and "the object there is 'A/B'" in err


def test_a_name_that_matches_neither_is_missing():
    assert build(tree(_MANGLED), names=["A-B"]).missing == ("A-B",)


# ------------------------------------------------------------------ the database file

def test_the_database_file_is_read_but_not_applied(capsys):
    built = build(tree(DATABASE, ACCOUNT), names=["ACCOUNT"])
    # Its dialect and charset still reach preflight…
    assert (built.dialect, built.charset) == (3, "UTF8")
    # …but the database-wide comment and grant are not applied.
    joined = " ".join(texts(built))
    assert "COMMENT ON DATABASE" not in joined and "GRANT CREATE TABLE" not in joined
    assert "2 database-level statement(s) left out" in capsys.readouterr().err


def test_with_database_opts_the_database_file_in():
    built = build(tree(DATABASE, ACCOUNT), names=["ACCOUNT"], with_database=True)
    joined = " ".join(texts(built))
    assert "COMMENT ON DATABASE" in joined and "GRANT CREATE TABLE" in joined


def test_a_full_run_applies_the_database_file():
    built = build(tree(DATABASE, ACCOUNT))
    assert "COMMENT ON DATABASE" in " ".join(texts(built))


# ------------------------------------------------------------------ stubs still apply

def test_a_selected_routine_still_gets_its_stub():
    routine = ("11_PROCEDURES/P.sql", "procedure",
               "SET TERM ^ ;\n\nCREATE OR ALTER PROCEDURE P\nAS\nBEGIN\n  X = 1;\nEND\n^\n\n"
               "SET TERM ; ^\n")
    built = build(tree(routine), names=["P"])
    assert [p.phase for p in built.statements] == [Phase.ROUTINE_STUB, Phase.ROUTINE]


# ------------------------------------------------------------------ --type vocabulary

@pytest.mark.parametrize("alias, key", [
    ("table", "table"), ("proc", "procedure"), ("procedure", "procedure"),
    ("udf", "external_function"), ("external-function", "external_function"),
    ("sequence", "generator"), ("GENERATOR", "generator"),
])
def test_the_type_aliases_are_fb_dumps_own(alias, key):
    assert select.resolve_type(alias) == key


def test_an_unknown_type_is_refused():
    with pytest.raises(KeyError):
        select.resolve_type("gibberish")
