"""The decision table, as data.

Every row is one statement fb-dump can emit and the phase it must land in. This
list *is* the classifier's contract: adding a rule means adding a row here.
"""

from __future__ import annotations

import pytest

from fb_restore.classify import classify
from fb_restore.model import Kind, Origin, Phase, Statement

CASES: list[tuple[str, Phase | None, str, str]] = [
    # statement, phase, kind, name
    ("SET SQL DIALECT 3", Phase.DIALECT, "dialect", "3"),
    ("CREATE ROLE READERS", Phase.ROLE, "role", "READERS"),
    ("CREATE COLLATION NOCASE\n   FOR UTF8\n   FROM UNICODE", Phase.COLLATION, "collation", "NOCASE"),
    ("ALTER CHARACTER SET UTF8 SET DEFAULT COLLATION UNICODE_CI",
     Phase.CHARACTER_SET, "collation", "UTF8"),
    ("DECLARE EXTERNAL FUNCTION F_ABS\n  INTEGER\nRETURNS INTEGER BY VALUE\n"
     "ENTRY_POINT 'IB_UDF_abs' MODULE_NAME 'ib_udf'", Phase.UDF, "external_function", "F_ABS"),
    ("CREATE SEQUENCE GEN_ID START WITH 1 INCREMENT BY 1", Phase.GENERATOR, "generator", "GEN_ID"),
    ("CREATE GENERATOR GEN_OLD", Phase.GENERATOR, "generator", "GEN_OLD"),
    ("CREATE OR ALTER EXCEPTION E_BUSY 'busy'", Phase.EXCEPTION, "exception", "E_BUSY"),
    ("CREATE DOMAIN D_MONEY AS NUMERIC(15,2)", Phase.DOMAIN, "domain", "D_MONEY"),
    ("CREATE TABLE ACCOUNT (\n  ID INTEGER\n)", Phase.TABLE, "table", "ACCOUNT"),
    ("CREATE GLOBAL TEMPORARY TABLE T (\n  ID INTEGER\n)\nON COMMIT DELETE ROWS",
     Phase.TABLE, "table", "T"),
    ("ALTER TABLE ACCOUNT ALTER COLUMN ID SET GENERATED ALWAYS",
     Phase.TABLE_ALTER, "table", "ACCOUNT"),
    ("ALTER TABLE ACCOUNT ALTER COLUMN ID SET INCREMENT BY 5", Phase.TABLE_ALTER, "table", "ACCOUNT"),
    ("ALTER TABLE ACCOUNT ALTER SQL SECURITY DEFINER", Phase.TABLE_ALTER, "table", "ACCOUNT"),
    ("ALTER TABLE ACCOUNT ADD NOTE VARCHAR(10)", Phase.TABLE_ALTER, "table", "ACCOUNT"),
    ("ALTER TABLE ACCOUNT ADD CONSTRAINT PK_A\n  PRIMARY KEY (ID)", Phase.KEY, "table", "ACCOUNT"),
    ("ALTER TABLE ACCOUNT ADD PRIMARY KEY (ID)", Phase.KEY, "table", "ACCOUNT"),
    ("ALTER TABLE ACCOUNT ADD CONSTRAINT UQ_A\n  UNIQUE (CODE)", Phase.KEY, "table", "ACCOUNT"),
    ("ALTER TABLE ACCOUNT ADD UNIQUE (CODE)", Phase.KEY, "table", "ACCOUNT"),
    ("ALTER TABLE ACCOUNT ADD CONSTRAINT CK_A\n  CHECK (ID > 0)", Phase.CHECK, "table", "ACCOUNT"),
    ("ALTER TABLE ACCOUNT ADD CHECK (ID > 0)", Phase.CHECK, "table", "ACCOUNT"),
    ("ALTER TABLE ACCOUNT ADD CONSTRAINT FK_A\n  FOREIGN KEY (OWNER_ID)\n  REFERENCES C (ID)",
     Phase.FOREIGN_KEY, "table", "ACCOUNT"),
    ("ALTER TABLE ACCOUNT ADD FOREIGN KEY (OWNER_ID)\n  REFERENCES C (ID)",
     Phase.FOREIGN_KEY, "table", "ACCOUNT"),
    ("CREATE INDEX IDX_A ON ACCOUNT (CODE)", Phase.INDEX, "index", "IDX_A"),
    ("CREATE UNIQUE DESCENDING INDEX IDX_B ON ACCOUNT (CODE)", Phase.INDEX, "index", "IDX_B"),
    ("CREATE INDEX IDX_C ON ACCOUNT COMPUTED BY (UPPER(CODE))", Phase.INDEX, "index", "IDX_C"),
    ("ALTER INDEX IDX_A INACTIVE", Phase.INDEX_STATE, "index", "IDX_A"),
    ("CREATE OR ALTER VIEW V (ID)\n   AS\n     SELECT ID FROM ACCOUNT", Phase.VIEW, "view", "V"),
    ("CREATE OR ALTER PACKAGE PKG\nAS\nBEGIN\nEND", Phase.ROUTINE_STUB, "package", "PKG"),
    ("RECREATE PACKAGE BODY PKG\nAS\nBEGIN\nEND", Phase.ROUTINE, "package", "PKG"),
    ("CREATE OR ALTER PROCEDURE P\nAS\nBEGIN\nEND", Phase.ROUTINE, "procedure", "P"),
    ("CREATE OR ALTER FUNCTION F\nRETURNS INTEGER\nAS\nBEGIN\nEND", Phase.ROUTINE, "function", "F"),
    ("CREATE OR ALTER FUNCTION F_UDR\nRETURNS INTEGER\nEXTERNAL NAME 'mod!fn' ENGINE UDR",
     Phase.ROUTINE_STUB, "function", "F_UDR"),
    ("CREATE OR ALTER PROCEDURE P_UDR\nEXTERNAL NAME 'mod!pr' ENGINE UDR",
     Phase.ROUTINE_STUB, "procedure", "P_UDR"),
    ("CREATE OR ALTER TRIGGER TR FOR ACCOUNT ACTIVE\nBEFORE INSERT POSITION 0\nAS\nBEGIN\nEND",
     Phase.TRIGGER, "trigger", "TR"),
    ("CREATE OR ALTER TRIGGER TR_DDL ACTIVE\nAFTER ANY DDL STATEMENT POSITION 0\nAS\nBEGIN\nEND",
     Phase.TRIGGER_DDL, "trigger", "TR_DDL"),
    ("CREATE OR ALTER TRIGGER TR_CT ACTIVE\nBEFORE CREATE TABLE POSITION 0\nAS\nBEGIN\nEND",
     Phase.TRIGGER_DDL, "trigger", "TR_CT"),
    ("CREATE OR ALTER TRIGGER TR_DB ACTIVE\nON CONNECT POSITION 0\nAS\nBEGIN\nEND",
     Phase.TRIGGER_DDL, "trigger", "TR_DB"),
    ("COMMENT ON TABLE ACCOUNT IS 'accounts'", Phase.COMMENT, "table", "ACCOUNT"),
    ("COMMENT ON COLUMN ACCOUNT.ID IS 'the key'", Phase.COMMENT, "table", "ACCOUNT"),
    ("COMMENT ON PARAMETER P.LIMIT_ IS 'how many'", Phase.COMMENT, "procedure", "P"),
    ("COMMENT ON EXTERNAL FUNCTION F_ABS IS 'abs'", Phase.COMMENT, "external_function", "F_ABS"),
    ("COMMENT ON CHARACTER SET UTF8 IS 'unicode'", Phase.COMMENT, "collation", "UTF8"),
    ("COMMENT ON DATABASE IS 'the database'", Phase.COMMENT, "database", ""),
    ("GRANT SELECT ON ACCOUNT TO USER JOE", Phase.GRANT, "grant", ""),
    ("GRANT EXECUTE ON PROCEDURE P TO ROLE READERS", Phase.GRANT, "grant", ""),
    ("GRANT READERS TO USER JOE WITH ADMIN OPTION", Phase.GRANT, "grant", ""),
]


def stmt(text: str, kind: Kind = Kind.SQL) -> Statement:
    return Statement(text, False, Origin("t.sql", 1, 0), kind)


@pytest.mark.parametrize("text, phase, kind, name", CASES,
                         ids=[c[0].split("\n")[0][:44] for c in CASES])
def test_decision_table(text, phase, kind, name):
    found = classify(stmt(text))
    assert (found.phase, found.kind, found.name) == (phase, kind, name)


def test_the_table_reaches_every_phase():
    """A phase nothing in the corpus reaches is a phase nothing proves."""
    reached = {classify(stmt(text)).phase for text, *_ in CASES}
    assert set(Phase) - reached == set()


def test_the_charset_comment_is_read_not_executed():
    found = classify(stmt("-- Default character set: WIN1251", Kind.COMMENT))
    assert (found.phase, found.kind, found.name, found.executable) == \
        (Phase.DIALECT, "charset", "WIN1251", False)


def test_an_ordinary_comment_is_neither_executed_nor_refused():
    found = classify(stmt("-- written by hand", Kind.COMMENT))
    assert found.phase is None and not found.executable and found.verdict == "ok"


@pytest.mark.parametrize("text", [
    "SET SQL DIALECT 3", "SET NAMES WIN1251", "SET AUTODDL ON", "SHOW TABLES",
    "COMMIT", "ROLLBACK", "SET TRANSACTION READ COMMITTED",
])
def test_client_side_commands_are_never_sent_to_the_server(text):
    assert classify(stmt(text)).executable is False


@pytest.mark.parametrize("text", [
    "CREATE DATABASE 'x.fdb'", "CREATE SCHEMA S", "DROP DATABASE",
    "DROP TABLE ACCOUNT", "CONNECT 'x.fdb'",
])
def test_statements_fb_restore_refuses(text):
    assert classify(stmt(text)).verdict == "forbidden"


@pytest.mark.parametrize("text", [
    "SELECT 1 FROM RDB$DATABASE", "ALTER SOMETHING WEIRD", "GIBBERISH",
])
def test_what_no_rule_matches_is_reported_not_guessed(text):
    assert classify(stmt(text)).verdict == "unknown"


@pytest.mark.parametrize("text", [
    "INSERT INTO T VALUES (1)", "UPDATE T SET A = 1", "DELETE FROM T",
    "MERGE INTO T USING S ON (1 = 1) WHEN MATCHED THEN UPDATE SET A = 1",
    "EXECUTE PROCEDURE P", "EXECUTE BLOCK AS BEGIN END",
])
def test_data_statements_are_known_and_run_last(text):
    found = classify(stmt(text))
    assert found.phase is None and found.kind == "dml" and found.verdict == "ok"


def test_a_keyword_in_a_body_does_not_reclassify_its_own_head():
    text = "CREATE OR ALTER PROCEDURE P\nAS\nBEGIN\n  EXECUTE STATEMENT 'ALTER TABLE T ADD X INT';\nEND"
    assert classify(stmt(text)).phase is Phase.ROUTINE


def test_quoted_identifiers_are_names_not_keywords():
    assert classify(stmt('CREATE TABLE "PRIMARY" (ID INTEGER)')).name == "PRIMARY"
    trigger = 'CREATE OR ALTER TRIGGER "FOR" ACTIVE\nAFTER ANY DDL STATEMENT POSITION 0\nAS\nBEGIN\nEND'
    assert classify(stmt(trigger)).phase is Phase.TRIGGER_DDL


def test_an_unrecognised_trigger_event_lands_in_the_late_phase():
    """Being wrong late is recoverable; being wrong early means the trigger fires
    on the rest of the restore."""
    assert classify(stmt("CREATE OR ALTER TRIGGER T ACTIVE\nPOSITION 0\nAS\nBEGIN\nEND")).phase \
        is Phase.TRIGGER_DDL
