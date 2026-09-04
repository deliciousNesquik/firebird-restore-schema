"""Ordering, stubs and what the planner refuses."""

from __future__ import annotations

import pytest

from fb_restore import plan as planner
from fb_restore.model import Phase
from fb_restore.source import Input, Source


def build(text: str, *, tree: bool = False, **kw):
    return planner.build(Input([Source("t.sql", text, database=False)], tree=tree), **kw)


def phases(built) -> list[Phase | None]:
    return [p.phase for p in built.statements]


def texts(built) -> list[str]:
    return [p.stmt.text for p in built.statements]


def test_statements_are_sorted_into_phases():
    built = build("GRANT SELECT ON T TO U;\n"
                  "CREATE TABLE T (A INT);\n"
                  "COMMENT ON TABLE T IS 'x';\n"
                  "SET SQL DIALECT 3;\n")
    assert phases(built) == [Phase.DIALECT, Phase.TABLE, Phase.COMMENT, Phase.GRANT]


def test_order_inside_a_phase_is_the_input_order():
    built = build("CREATE TABLE B (A INT);\nCREATE TABLE A (A INT);\n")
    assert [p.name for p in built.statements] == ["B", "A"]


def test_a_foreign_key_is_applied_after_every_table():
    built = build("ALTER TABLE A ADD CONSTRAINT FK\n  FOREIGN KEY (B_ID)\n  REFERENCES B (ID);\n"
                  "CREATE TABLE B (ID INT);\n")
    assert phases(built) == [Phase.TABLE, Phase.FOREIGN_KEY]


def test_the_dialect_and_charset_are_carried_out_of_the_input():
    built = build("SET SQL DIALECT 3;\n\n-- Default character set: WIN1251\n")
    assert (built.dialect, built.charset) == (3, "WIN1251")


# ------------------------------------------------------------------ stubs

_ROUTINES = ("SET TERM ^ ;\n"
             "CREATE OR ALTER PROCEDURE P\nRETURNS (N INTEGER)\nAS\nBEGIN\n  SUSPEND;\nEND\n^\n"
             "CREATE OR ALTER FUNCTION F\nRETURNS INTEGER DETERMINISTIC\nAS\n"
             "BEGIN\n  RETURN 1;\nEND\n^\n"
             "SET TERM ; ^\n")


def test_a_tree_gets_stubs_a_script_does_not():
    tree = build(_ROUTINES, tree=True)
    assert phases(tree) == [Phase.ROUTINE_STUB, Phase.ROUTINE_STUB, Phase.ROUTINE, Phase.ROUTINE]
    assert phases(build(_ROUTINES)) == [Phase.ROUTINE, Phase.ROUTINE]


def test_a_stub_is_the_header_with_an_empty_body():
    built = build(_ROUTINES, tree=True)
    stub = texts(built)[0]
    assert stub == "CREATE OR ALTER PROCEDURE P\nRETURNS (N INTEGER)\nAS\nBEGIN\n  SUSPEND;\nEND"
    # A function's stub keeps neither the body nor DETERMINISTIC, which firebird-lib
    # adds only to the real definition.
    assert texts(built)[1] == "CREATE OR ALTER FUNCTION F\nRETURNS INTEGER\nAS\nBEGIN\nEND"


def test_stubs_can_be_forced_or_forbidden():
    assert phases(build(_ROUTINES, stubs="always")) == \
        [Phase.ROUTINE_STUB, Phase.ROUTINE_STUB, Phase.ROUTINE, Phase.ROUTINE]
    assert phases(build(_ROUTINES, tree=True, stubs="never")) == [Phase.ROUTINE, Phase.ROUTINE]


def test_no_stub_is_made_for_an_external_routine():
    built = build("CREATE OR ALTER FUNCTION F\nRETURNS INTEGER\n"
                  "EXTERNAL NAME 'mod!fn' ENGINE UDR;\n", tree=True)
    assert phases(built) == [Phase.ROUTINE_STUB]


def test_a_routine_without_a_body_separator_is_left_alone(capsys):
    built = build("CREATE OR ALTER PROCEDURE P (A INTEGER);\n", tree=True)
    assert phases(built) == [Phase.ROUTINE]
    assert "cannot find the body separator" in capsys.readouterr().err


def test_the_header_a_script_already_carries_is_recognised():
    """fb-dump's script defines a routine twice; the first one is the header, and it
    has to go back to the phase it came from."""
    script = ("SET TERM ^ ;\n"
              "CREATE OR ALTER PROCEDURE P\nAS\nBEGIN\nEND\n^\n"
              "CREATE OR ALTER PROCEDURE P\nAS\nBEGIN\n  X = 1;\nEND\n^\n"
              "SET TERM ; ^\n")
    assert phases(build(script)) == [Phase.ROUTINE_STUB, Phase.ROUTINE]


# ------------------------------------------------------------------ refusals

def test_a_forbidden_statement_stops_the_run():
    with pytest.raises(planner.PlanError, match="never drops anything"):
        build("DROP TABLE T;\n")


def test_an_unclassified_statement_stops_the_run_unless_allowed(capsys):
    with pytest.raises(planner.PlanError, match="could not be classified"):
        build("CREATE TABLE T (A INT);\nGIBBERISH HERE;\n")
    built = build("CREATE TABLE T (A INT);\nGIBBERISH HERE;\n", allow_unknown=True)
    assert phases(built) == [Phase.TABLE, None]          # last, in input order
    assert "not classified" in capsys.readouterr().err


def test_data_statements_run_after_the_schema_without_a_flag():
    built = build("INSERT INTO T VALUES (1);\nCREATE TABLE T (A INT);\n")
    assert phases(built) == [Phase.TABLE, None]


def test_a_split_failure_is_reported_as_a_plan_failure():
    with pytest.raises(planner.PlanError, match="unterminated string"):
        build("INSERT INTO T VALUES ('x);\n")


# ------------------------------------------------------------------ skipping

def test_whole_phases_can_be_left_out(capsys):
    source = "CREATE TABLE T (A INT);\nGRANT SELECT ON T TO U;\nCOMMENT ON TABLE T IS 'x';\n"
    built = build(source, skip=frozenset({"grant", "comment"}))
    assert phases(built) == [Phase.TABLE]
    assert "2 statement(s) skipped" in capsys.readouterr().err


def test_skipping_a_category_leaves_the_rest_alone():
    built = build("CREATE TABLE T (A INT);\nCREATE INDEX I ON T (A);\n", skip=frozenset({"index"}))
    assert [p.name for p in built.statements] == ["T"]


# ------------------------------------------------------------------ output

def test_a_statement_keeps_its_place_in_the_input():
    """The index is where the statement was written, not where it will be applied:
    a failure report sends the reader back to the file, in file order."""
    built = build("GRANT SELECT ON T TO U;\nCREATE TABLE T (A INT);\n")
    assert [p.phase for p in built.statements] == [Phase.TABLE, Phase.GRANT]
    assert [p.stmt.origin.index for p in built.statements] == [1, 0]
    assert [p.stmt.origin.line for p in built.statements] == [2, 1]


def test_the_plan_is_printed_as_a_runnable_script():
    import io
    built = build("CREATE TABLE T (A INT);\n")
    buffer = io.StringIO()
    assert planner.write_plan(built, buffer) == 1
    assert buffer.getvalue() == "CREATE TABLE T (A INT);\n\n"
