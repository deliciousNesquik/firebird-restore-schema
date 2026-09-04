"""Which apply phase a statement belongs to.

fb-dump assigns a :class:`~fb_restore.model.Phase` while it generates a statement,
from catalog facts it already has. A tree records none of that — a file is just
text — so fb-restore has to read the phase back out of the SQL. This module is
that reader, and it is a matcher, not a parser: it looks at the leading words of
a statement and nothing else.

Two rules keep the matching honest:

* only the **head** is examined — everything from the first depth-0 ``AS`` onward
  is ignored, so an ``ALTER TABLE`` inside a procedure body cannot reclassify the
  ``CREATE`` that contains it;
* only **bare** words can match a keyword, so a table called ``"PRIMARY"`` or a
  trigger called ``"FOR"`` is read as a name.

What does not match the table is not guessed at: it is reported by file and line
and stops the run unless ``--allow-unknown`` is given.
"""

from __future__ import annotations

import re
from dataclasses import dataclass

from .model import Kind, Phase, Statement
from .script import Token, iter_tokens

# Statements that make no sense here, whatever the user meant. Never overridable:
# fb-restore applies a schema to a database somebody else created, and it never
# removes anything.
_FORBIDDEN = {
    ("CREATE", "DATABASE"): "fb-restore never creates a database: create it first and pass -d",
    ("CREATE", "SCHEMA"): "fb-restore never creates a database: create it first and pass -d",
    ("DROP", "DATABASE"): "fb-restore never drops anything",
    ("CONNECT",): "the input selects its own database; fb-restore connects with -d",
}

# isql client commands: meaningless to the server, dropped with a warning.
_ISQL = frozenset({
    "AUTODDL", "BAIL", "BLOBDISPLAY", "COUNT", "ECHO", "HEADING", "LIST", "PLAN",
    "PLANONLY", "ROWCOUNT", "SQLDA_DISPLAY", "STATS", "TIME", "WARNINGS", "WIDTH",
})
_ISQL_VERBS = frozenset({"SHOW", "INPUT", "OUTPUT", "SHELL", "EDIT", "HELP", "QUIT", "EXIT"})
_TX_VERBS = frozenset({"COMMIT", "ROLLBACK"})
_DML_VERBS = frozenset({"INSERT", "UPDATE", "DELETE", "MERGE"})

_INDEX_MODIFIERS = frozenset({"UNIQUE", "ASC", "ASCENDING", "DESC", "DESCENDING"})
_DB_TRIGGER_EVENTS = frozenset({"CONNECT", "DISCONNECT", "TRANSACTION"})

# COMMENT ON <kind> — two-word kinds first so the longer match wins.
_COMMENT_KINDS: tuple[tuple[tuple[str, ...], str], ...] = (
    (("EXTERNAL", "FUNCTION"), "external_function"),
    (("CHARACTER", "SET"), "collation"),
    (("PACKAGE", "BODY"), "package"),
    (("TABLE",), "table"), (("VIEW",), "view"), (("COLUMN",), "table"),
    (("DOMAIN",), "domain"), (("INDEX",), "index"), (("TRIGGER",), "trigger"),
    (("PROCEDURE",), "procedure"), (("FUNCTION",), "function"), (("PARAMETER",), "procedure"),
    (("EXCEPTION",), "exception"), (("SEQUENCE",), "generator"), (("GENERATOR",), "generator"),
    (("ROLE",), "role"), (("COLLATION",), "collation"), (("PACKAGE",), "package"),
    (("DATABASE",), "database"), (("FILTER",), "filter"), (("USER",), "user"),
    (("MAPPING",), "mapping"),
)

_CHARSET_COMMENT = re.compile(r"^--\s*default\s+character\s+set\s*:\s*(\S+)", re.IGNORECASE)
_DIALECT = re.compile(r"^\s*SET\s+SQL\s+DIALECT\s+(\d+)", re.IGNORECASE)
# Numbers are not identifiers, so the dialect is read from the text, not the tokens.


@dataclass(frozen=True)
class Classification:
    phase: Phase | None       # None: no rule matched, or the statement is not ours to order
    kind: str = ""            # a CATEGORY_KEYS value, or "dialect"/"charset"/"dml"/"isql"
    name: str = ""            # object name as written
    executable: bool = True   # False: a client-side directive or a comment
    verdict: str = "ok"       # ok | unknown | forbidden
    reason: str = ""          # why it was refused or dropped


def _head(text: str) -> list[Token]:
    """Tokens before the body: everything from the first depth-0 ``AS`` is dropped.

    Unbounded, because the head itself can be long: a routine's parameters come
    before its ``AS``, and ``EXTERNAL NAME … ENGINE`` — the only thing that tells
    a UDR from a PSQL routine — comes after them."""
    out: list[Token] = []
    for token in iter_tokens(text, limit=None):
        if out and not token.quoted and token.depth == 0 and token.word == "AS":
            break
        out.append(token)
    return out


def _words(head: list[Token]) -> list[str]:
    """Bare words only; a quoted identifier becomes "" so positions still line up."""
    return ["" if t.quoted else t.word for t in head]


def _name(head: list[Token], at: int) -> str:
    return head[at].word if 0 <= at < len(head) else ""


def classify(stmt: Statement) -> Classification:
    """The phase, kind and object name of one statement."""
    if stmt.kind is Kind.COMMENT:
        found = _CHARSET_COMMENT.match(stmt.text)
        if found:
            return Classification(Phase.DIALECT, "charset", found.group(1), executable=False)
        return Classification(None, "comment", executable=False)

    head = _head(stmt.text)
    if not head:
        return Classification(None, verdict="unknown", reason="no recognisable keyword")
    ws = _words(head)

    for keys, why in _FORBIDDEN.items():
        if tuple(ws[:len(keys)]) == keys:
            return Classification(None, verdict="forbidden", reason=why)
    if ws[0] == "DROP":
        return Classification(None, verdict="forbidden",
                              reason="fb-restore applies a schema and never drops anything")

    directive = _directive(ws, head, stmt.text)
    if directive is not None:
        return directive

    verb, rest = _verb(ws)
    if verb is None:
        return Classification(None, verdict="unknown", reason=f"unexpected {ws[0]!r}")
    return _object(verb, ws, head, rest)


def _directive(ws: list[str], head: list[Token], text: str) -> Classification | None:
    """Client-side commands: recognised so they are never sent to the server."""
    if ws[0] == "SET" and len(ws) >= 3 and ws[1] == "SQL" and ws[2] == "DIALECT":
        found = _DIALECT.match(text)
        return Classification(Phase.DIALECT, "dialect", found.group(1) if found else "",
                              executable=False)
    if ws[0] == "SET" and len(ws) >= 2 and ws[1] == "NAMES":
        return Classification(Phase.DIALECT, "names", _name(head, 2), executable=False)
    if ws[0] == "SET" and len(ws) >= 2 and ws[1] == "TRANSACTION":
        return Classification(None, "tx", executable=False,
                              reason="fb-restore manages its own transactions")
    if ws[0] == "SET" and len(ws) >= 2 and ws[1] in _ISQL:
        return Classification(None, "isql", executable=False, reason="isql setting, ignored")
    if ws[0] in _ISQL_VERBS:
        return Classification(None, "isql", executable=False, reason="isql command, ignored")
    if ws[0] in _TX_VERBS:
        return Classification(None, "tx", executable=False,
                              reason="fb-restore manages its own transactions")
    return None


def _verb(ws: list[str]) -> tuple[str | None, int]:
    """The creating verb and where the object type starts. ``CREATE OR ALTER`` counts as one."""
    if ws[0] == "CREATE" and ws[1:3] == ["OR", "ALTER"]:
        return "CREATE_OR_ALTER", 3
    if ws[0] in ("CREATE", "RECREATE", "ALTER", "DECLARE", "COMMENT", "GRANT", "REVOKE"):
        return ws[0], 1
    if ws[0] in _DML_VERBS or ws[0] == "EXECUTE":
        return "DML", 1
    return None, 0


def _object(verb: str, ws: list[str], head: list[Token], at: int) -> Classification:
    if verb == "DML":
        return Classification(None, "dml")
    if verb in ("GRANT", "REVOKE"):
        return Classification(Phase.GRANT, "grant")
    if verb == "COMMENT":
        return _comment(ws, head, at)
    if verb == "DECLARE":
        if ws[at:at + 3] == ["EXTERNAL", "FUNCTION"] or ws[at:at + 2] == ["EXTERNAL", "FUNCTION"]:
            return Classification(Phase.UDF, "external_function", _name(head, at + 2))
        if ws[at:at + 1] == ["FILTER"]:
            return Classification(Phase.UDF, "filter", _name(head, at + 1))
        return Classification(None, verdict="unknown", reason="unknown DECLARE")

    while at < len(ws) and ws[at] in _INDEX_MODIFIERS | {"GLOBAL", "TEMPORARY"}:
        at += 1
    what = ws[at] if at < len(ws) else ""
    name = _name(head, at + 1)

    if what == "ROLE":
        return Classification(Phase.ROLE, "role", name)
    if what == "COLLATION":
        return Classification(Phase.COLLATION, "collation", name)
    if what == "CHARACTER" and ws[at:at + 2] == ["CHARACTER", "SET"]:
        return Classification(Phase.CHARACTER_SET, "collation", _name(head, at + 2))
    if what == "DATABASE":
        return Classification(Phase.DIALECT, "database")
    if what in ("SEQUENCE", "GENERATOR"):
        return Classification(Phase.GENERATOR, "generator", name)
    if what == "EXCEPTION":
        return Classification(Phase.EXCEPTION, "exception", name)
    if what == "DOMAIN":
        return Classification(Phase.DOMAIN, "domain", name)
    if what == "TABLE":
        return _table(verb, ws, head, at + 1)
    if what == "INDEX":
        if verb == "ALTER":
            return Classification(Phase.INDEX_STATE, "index", name)
        return Classification(Phase.INDEX, "index", name)
    if what == "VIEW":
        return Classification(Phase.VIEW, "view", name)
    if what == "PACKAGE":
        if ws[at + 1:at + 2] == ["BODY"]:
            return Classification(Phase.ROUTINE, "package", _name(head, at + 2))
        return Classification(Phase.ROUTINE_STUB, "package", name)
    if what in ("PROCEDURE", "FUNCTION"):
        kind = what.lower()
        # A routine in an external engine is header-only: it has no body to defer,
        # so it belongs with the stubs, exactly where fb-dump puts it.
        external = "EXTERNAL" in ws and "ENGINE" in ws
        return Classification(Phase.ROUTINE_STUB if external else Phase.ROUTINE, kind, name)
    if what == "TRIGGER":
        return Classification(_trigger_phase(ws[at + 2:]), "trigger", name)
    return Classification(None, verdict="unknown", reason=f"unknown object type {what or '?'}")


def _trigger_phase(rest: list[str]) -> Phase:
    """DML triggers run first, DDL and database triggers last.

    fb-dump writes ``FOR <relation>`` for a DML trigger and never for the others,
    so that word decides. Anything unrecognised goes to the late phase: a trigger
    created there can be wrong, but it cannot fire on the rest of the restore."""
    if "FOR" in rest:
        return Phase.TRIGGER
    if "ON" in rest and set(rest) & _DB_TRIGGER_EVENTS:
        return Phase.TRIGGER_DDL
    return Phase.TRIGGER_DDL


def _comment(ws: list[str], head: list[Token], at: int) -> Classification:
    if ws[at:at + 1] != ["ON"]:
        return Classification(None, verdict="unknown", reason="COMMENT without ON")
    at += 1
    for words, kind in _COMMENT_KINDS:
        if tuple(ws[at:at + len(words)]) == words:
            # COMMENT ON DATABASE has no subject: the next word is already IS.
            name = "" if kind == "database" else _name(head, at + len(words))
            return Classification(Phase.COMMENT, kind, name)
    return Classification(Phase.COMMENT, "comment", _name(head, at))


def _table(verb: str, ws: list[str], head: list[Token], at: int) -> Classification:
    """``CREATE TABLE`` and the four different things ``ALTER TABLE`` can be."""
    name = _name(head, at)
    if verb != "ALTER":
        return Classification(Phase.TABLE, "table", name)
    at += 1
    action = ws[at] if at < len(ws) else ""
    if action == "ADD":
        rest = ws[at + 1:]
        if rest[:1] == ["CONSTRAINT"]:
            rest = rest[2:]                       # skip the constraint's own name
        if rest[:2] == ["PRIMARY", "KEY"] or rest[:1] == ["UNIQUE"]:
            return Classification(Phase.KEY, "table", name)
        if rest[:1] == ["CHECK"]:
            return Classification(Phase.CHECK, "table", name)
        if rest[:2] == ["FOREIGN", "KEY"]:
            return Classification(Phase.FOREIGN_KEY, "table", name)
    return Classification(Phase.TABLE_ALTER, "table", name)
