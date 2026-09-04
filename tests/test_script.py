"""The splitter: everything fb-dump can write, and what a hand-edited file adds."""

from __future__ import annotations

import pytest

from fb_restore.model import Kind
from fb_restore.render import render
from fb_restore.script import SplitError, iter_tokens, split


def texts(source: str, **kw) -> list[str]:
    return [s.text for s in split(source, "t.sql", **kw).statements]


# ------------------------------------------------------------------ round trip

@pytest.mark.parametrize("items", [
    [("CREATE TABLE T (A INT)", False)],
    [("CREATE TABLE T (A INT)", False), ("ALTER TABLE T ADD B INT", False)],
    [("CREATE OR ALTER PROCEDURE P AS BEGIN END", True)],
    [("CREATE OR ALTER PROCEDURE P AS BEGIN END", True),
     ("COMMENT ON PROCEDURE P IS 'x'", False),
     ("GRANT EXECUTE ON PROCEDURE P TO U", False)],
    [("SET SQL DIALECT 3", False), ("-- Default character set: UTF8", False)],
    [("CREATE OR ALTER PACKAGE K AS BEGIN END", True),
     ("RECREATE PACKAGE BODY K AS BEGIN END", True)],
])
def test_split_undoes_render(items):
    """The property the whole tool rests on: what fb-dump writes, fb-restore reads back."""
    assert texts(render(items)) == [text for text, _ in items]


def test_psql_flag_follows_the_set_term_block():
    out = split(render([("CREATE PROCEDURE P AS BEGIN END", True),
                        ("COMMENT ON PROCEDURE P IS 'x'", False)]), "t.sql").statements
    assert [s.psql for s in out] == [True, False]


def test_terminator_is_whatever_the_file_declares():
    # A body containing '^' makes fb-dump pick '~'; assuming '^' would cut it in half.
    source = render([("CREATE PROCEDURE P AS BEGIN v = 'a^b'; END", True)])
    assert "SET TERM ~ ;" in source
    assert texts(source) == ["CREATE PROCEDURE P AS BEGIN v = 'a^b'; END"]


def test_multi_character_terminator():
    assert texts("SET TERM ^^ ;\nCREATE PROCEDURE P AS BEGIN END^^\n") == \
        ["CREATE PROCEDURE P AS BEGIN END"]


# ------------------------------------------------------------------ what must not cut

@pytest.mark.parametrize("statement", [
    "INSERT INTO T VALUES ('a;b')",
    'CREATE TABLE "A;B" (X INT)',
    "CREATE TABLE T (X INT) -- ends; here\n",
    "CREATE TABLE T (/* a ; comment */ X INT)",
    "INSERT INTO T VALUES ('it''s; fine')",
    "INSERT INTO T VALUES (q'{it's; fine}')",
    "INSERT INTO T VALUES (q'!a;b!')",
])
def test_terminators_inside_literals_and_comments_do_not_cut(statement):
    assert texts(statement + ";\n") == [statement.rstrip("\n")]


def test_a_word_ending_in_q_is_not_an_alternative_literal():
    assert texts("SELECT AQ'x;y' FROM T;\n") == ["SELECT AQ'x;y' FROM T"]


def test_block_comments_do_not_nest():
    # The comment ends at the first */, so the ';' that follows is a real terminator.
    # A leading block comment stays attached to the statement it documents.
    out = texts("/* outer /* inner */ CREATE TABLE T (A INT);\n")
    assert len(out) == 1 and out[0].endswith("CREATE TABLE T (A INT)")


# ------------------------------------------------------------------ comments

def test_leading_comment_lines_are_statements_of_their_own():
    out = split("-- one\n-- two\nCREATE TABLE T (A INT);\n", "t.sql").statements
    assert [s.kind for s in out] == [Kind.COMMENT, Kind.COMMENT, Kind.SQL]
    assert [s.origin.line for s in out] == [1, 2, 3]


def test_a_set_term_is_still_a_directive_when_comments_precede_it():
    """A --write-failed script writes the diagnosis above the statement, so the
    comment and the SET TERM land between the same pair of terminators."""
    out = split("-- why it failed\nSET TERM ^ ;\nCREATE PROCEDURE P AS BEGIN END\n^\n", "t.sql")
    assert [(s.kind, s.text) for s in out.statements] == [
        (Kind.COMMENT, "-- why it failed"),
        (Kind.SQL, "CREATE PROCEDURE P AS BEGIN END"),
    ]
    assert out.statements[1].psql and not out.statements[1].recovered


def test_a_trailing_comment_stays_inside_its_statement():
    assert texts("GRANT SELECT ON T TO U -- by hand\n;\n") == ["GRANT SELECT ON T TO U -- by hand"]


# ------------------------------------------------------------------ diagnostics

def test_origin_carries_file_and_line():
    out = split("\n\nCREATE TABLE T (A INT);\n\nCREATE TABLE U (B INT);\n", "07_TABLES/T.sql")
    assert [(s.origin.source, s.origin.line, s.origin.index) for s in out.statements] == \
        [("07_TABLES/T.sql", 3, 0), ("07_TABLES/T.sql", 5, 1)]


def test_indices_continue_across_files():
    assert [s.origin.index for s in split("A;B;", "t.sql", start_index=7).statements] == [7, 8]


@pytest.mark.parametrize("source, message", [
    ("CREATE TABLE T (A CHAR(1) DEFAULT 'x);\n", "unterminated string literal"),
    ('CREATE TABLE "T (A INT);\n', "unterminated quoted identifier"),
    ("/* never closed\nCREATE TABLE T (A INT);\n", "unterminated block comment"),
    ("INSERT INTO T VALUES (q'{never closed);\n", "unterminated alternative string"),
])
def test_unterminated_input_is_an_error_with_a_line(source, message):
    with pytest.raises(SplitError, match=message) as caught:
        split(source, "t.sql")
    assert caught.value.source == "t.sql" and caught.value.line >= 1


def test_a_missing_final_terminator_is_a_warning_not_a_loss():
    out = split("CREATE TABLE T (A INT)\n", "t.sql")
    assert [s.text for s in out.statements] == ["CREATE TABLE T (A INT)"]
    assert "not terminated" in out.warnings[0]


def test_empty_and_comment_only_input():
    assert split("", "t.sql").statements == []
    assert split("\n\n   \n", "t.sql").statements == []
    assert [s.kind for s in split("-- nothing here\n", "t.sql").statements] == [Kind.COMMENT]


def test_crlf_and_bom_are_normalised():
    out = split("﻿CREATE TABLE T (A INT);\r\nCREATE TABLE U (B INT);\r\n", "t.sql")
    assert [s.origin.line for s in out.statements] == [1, 2]
    assert "\r" not in "".join(s.text for s in out.statements)


# ------------------------------------------------------------------ PSQL recovery

_UNWRAPPED = """CREATE OR ALTER PROCEDURE P
RETURNS (N INTEGER)
AS
DECLARE VARIABLE I INTEGER;
BEGIN
  I = 0;
  CASE WHEN I = 0 THEN I = 1; END
  SUSPEND;
END;
COMMENT ON PROCEDURE P IS 'x';
"""


def test_a_body_without_set_term_is_recovered_whole():
    out = split(_UNWRAPPED, "t.sql")
    assert len(out.statements) == 2
    body, comment = out.statements
    assert body.text.endswith("END") and body.psql and body.recovered
    assert comment.text.startswith("COMMENT ON")
    assert "without a SET TERM" in out.warnings[0]


def test_recovery_can_be_refused():
    assert len(split(_UNWRAPPED, "t.sql", recover=False).statements) > 2


def test_recovery_refuses_to_guess_at_a_broken_body():
    with pytest.raises(SplitError, match="does not end in END"):
        split("CREATE PROCEDURE P AS BEGIN\n  I = 1;\n", "t.sql")


# ------------------------------------------------------------------ tokens

def test_tokens_skip_literals_and_report_quoting():
    tokens = list(iter_tokens("""SELECT 'CREATE', "Order Line" FROM T"""))
    assert [(t.word, t.quoted) for t in tokens] == \
        [("SELECT", False), ("Order Line", True), ("FROM", False), ("T", False)]


def test_tokens_track_parenthesis_depth():
    assert [(t.word, t.depth) for t in iter_tokens("CREATE TABLE T (A INT)")][-1] == ("INT", 1)
