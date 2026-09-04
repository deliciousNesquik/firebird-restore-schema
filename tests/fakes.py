"""Fakes of firebird-lib schema objects that emit *realistic* DDL.

fb-dump's own fakes return placeholder SQL (``CREATE OBJ X``) because what they
test is plumbing. Here the SQL itself is under test — the classifier reads it —
so every object produces the statement firebird-lib would produce, in the same
shape: the same line breaks around ``AS``, the same ``RETURNS`` clause, the same
``ALTER TABLE … ADD CONSTRAINT`` wording.

These fakes are fed to fb-dump's own writer in tests/test_invariance.py, so they
have to satisfy fb_dump.categories: every attribute it reads has to exist.
"""

from __future__ import annotations

import re
from typing import Any

_COLLECTIONS = (
    "roles", "collations", "functions", "generators", "exceptions", "domains", "tables",
    "indices", "views", "procedures", "packages", "triggers", "privileges", "character_sets",
    "constraints",
)
_PLAIN = re.compile(r"^[A-Z][A-Z0-9_$]*$")


def quoted(name: str) -> str:
    return name if _PLAIN.match(name) else '"' + name.replace('"', '""') + '"'


class FPriv:
    """A row of RDB$USER_PRIVILEGES."""

    def __init__(self, user: str, priv: str, subject: str, *, subject_type: int = 0,
                 user_type: int = 8, field: str | None = None, grant: bool = False,
                 grantor: str = "SYSDBA") -> None:
        self.user_name = user
        self.privilege = priv
        self.subject_name = subject
        self.subject_type = subject_type
        self.user_type = user_type
        self.field_name = field
        self.grantor_name = grantor
        self._grant = grant
        self._attributes: dict[str, Any] = {}

    def has_grant(self) -> bool:
        return self._grant


class FIndex:
    def __init__(self, segments: list[str]) -> None:
        self.segment_names = segments


class FConstraint:
    """A table constraint, rendered the way firebird-lib renders one."""

    def __init__(self, name: str, kind: str, segments: list[str] | None = None,
                 partner: tuple[str, list[str]] | None = None, expression: str = "") -> None:
        self.name = name
        self.kind = kind                     # pkey | unique | check | fkey
        self.index = FIndex(segments) if segments is not None else None
        self.expression = expression
        self.partner_constraint = None
        self._partner = partner
        if partner is not None:
            self.partner_constraint = FConstraint(f"{name}_P", "pkey", partner[1])

    def is_pkey(self) -> bool: return self.kind == "pkey"
    def is_unique(self) -> bool: return self.kind == "unique"
    def is_check(self) -> bool: return self.kind == "check"
    def is_fkey(self) -> bool: return self.kind == "fkey"
    def is_not_null(self) -> bool: return self.kind == "not_null"

    def get_sql_for(self, action: str, **kw: Any) -> str:
        table = kw.get("table", "T")
        head = f"ALTER TABLE {table} ADD CONSTRAINT {quoted(self.name)}\n  "
        segments = ",".join(self.index.segment_names) if self.index else ""
        if self.kind == "pkey":
            return f"{head}PRIMARY KEY ({segments})"
        if self.kind == "unique":
            return f"{head}UNIQUE ({segments})"
        if self.kind == "check":
            return f"{head}{self.expression or 'CHECK (1 = 1)'}"
        partner_table, partner_cols = self._partner or ("P", ["ID"])
        return (f"{head}FOREIGN KEY ({segments})\n"
                f"  REFERENCES {partner_table} ({','.join(partner_cols)})")


class FGenerator:
    def __init__(self, increment: int | None = None, initial: int | None = None) -> None:
        self.increment = increment
        self.inital_value = initial


class FChild:
    """A column or a routine parameter."""

    def __init__(self, name: str, description: str | None = None, *, identity: int | None = None,
                 generator: FGenerator | None = None, datatype: str = "INTEGER",
                 owner: str = "T") -> None:
        self.name = name
        self.description = description
        self._attributes = {"RDB$IDENTITY_TYPE": identity}
        self.generator = generator
        self.datatype = datatype
        self.owner = owner

    def is_identity(self) -> bool:
        return self._attributes["RDB$IDENTITY_TYPE"] is not None

    def get_quoted_name(self) -> str:
        return quoted(self.name)

    def get_sql_definition(self) -> str:
        return f"{quoted(self.name)} {self.datatype}"

    def get_sql_for(self, action: str, **kw: Any) -> str:
        kind = "PARAMETER" if self.owner.startswith("@") else "COLUMN"
        owner = self.owner.lstrip("@")
        return (f"COMMENT ON {kind} {owner}.{quoted(self.name)} IS "
                f"'{(self.description or '').replace(chr(39), chr(39) * 2)}'")


class FObj:
    """A schema object. ``kind`` selects which DDL its actions produce."""

    def __init__(self, name: str, kind: str = "table", *, sys: bool = False,
                 external: bool = False, packaged: bool = False, enforcer: bool = False,
                 inactive: bool = False, owner: str = "SYSDBA", description: str | None = None,
                 body: str | None = None, constraints: list[FConstraint] | None = None,
                 columns: list[FChild] | None = None, input_params: list[FChild] | None = None,
                 output_params: list[FChild] | None = None, attributes: dict[str, Any] | None = None,
                 segments: list[str] | None = None, expression: bool = False,
                 increment: int | None = None, initial: int | None = None,
                 deterministic: int | None = None, ddl: bool = False, relation: Any = None,
                 active: bool = True, position: int = 0, source: str | None = None,
                 type_string: str = "BEFORE INSERT", returns: str = "INTEGER",
                 message: str = "boom", datatype: str = "INTEGER", table: str = "T",
                 query: str = "SELECT 1 FROM RDB$DATABASE") -> None:
        self.name = name
        self.kind = kind
        self.owner_name = owner
        self.description = description
        self.body = body
        self.constraints = constraints or []
        self.columns = columns or []
        self.input_params = input_params or []
        self.output_params = output_params or []
        self._attributes = attributes or {}
        self.segment_names = segments or []
        self.increment = increment
        self.inital_value = initial
        self.deterministic_flag = deterministic
        self.relation = relation
        self.active = active
        self.sequence = position
        self.source = source if source is not None else "BEGIN\nEND"
        self._type_string = type_string
        self.returns = returns
        self.message = message
        self.datatype = datatype
        self.table = table
        self.query = query
        self._sys, self._ext, self._pkg = sys, external, packaged
        self._enf, self._inactive = enforcer, inactive
        self._expr, self._ddl = expression, ddl

    def is_sys_object(self) -> bool: return self._sys
    def is_external(self) -> bool: return self._ext
    def is_packaged(self) -> bool: return self._pkg
    def is_enforcer(self) -> bool: return self._enf
    def is_inactive(self) -> bool: return self._inactive
    def is_expression(self) -> bool: return self._expr
    def is_ddl_trigger(self) -> bool: return self._ddl
    def get_quoted_name(self) -> str: return quoted(self.name)
    def get_type_as_string(self) -> str: return self._type_string

    # ------------------------------------------------------------------ DDL
    def _params(self) -> str:
        if not self.input_params:
            return "\n"
        if len(self.input_params) == 1:
            return f" ({self.input_params[0].get_sql_definition()})\n"
        inner = ",\n".join(f"  {p.get_sql_definition()}" for p in self.input_params)
        return f" (\n{inner}\n)\n"

    def _returns(self) -> str:
        if not self.output_params:
            return ""
        if len(self.output_params) == 1:
            return f"RETURNS ({self.output_params[0].get_sql_definition()})\n"
        inner = ",\n".join(f"  {p.get_sql_definition()}" for p in self.output_params)
        return f"RETURNS (\n{inner}\n)\n"

    def _create(self, no_code: bool) -> str:
        name = quoted(self.name)
        if self.kind == "table":
            cols = ",\n".join(f"  {c.get_sql_definition()}" for c in self.columns) or "  ID INTEGER"
            return f"CREATE TABLE {name} (\n{cols}\n)"
        if self.kind == "view":
            cols = ", ".join(quoted(c.name) for c in self.columns)
            return f"CREATE VIEW {name} ({cols})\n   AS\n     {self.query}"
        if self.kind == "procedure":
            body = ("BEGIN\nEND" if "SUSPEND" not in self.source else "BEGIN\n  SUSPEND;\nEND")
            tail = body if no_code else self.source
            return f"CREATE PROCEDURE {name}{self._params()}{self._returns()}AS\n{tail}"
        if self.kind == "function":
            tail = "BEGIN\nEND" if no_code else self.source
            return (f"CREATE FUNCTION {name}{self._params()}RETURNS {self.returns}\n"
                    f"AS\n{tail}")
        if self.kind == "package":
            return f"CREATE PACKAGE {name}\nAS\n{self.source}"
        if self.kind == "trigger":
            target = f" FOR {quoted(self.relation.name)}" if self.relation is not None else ""
            state = "ACTIVE" if self.active else "INACTIVE"
            return (f"CREATE TRIGGER {name}{target} {state}\n"
                    f"{self._type_string} POSITION {self.sequence}\n{self.source}")
        if self.kind == "generator":
            return f"CREATE SEQUENCE {name}"
        if self.kind == "exception":
            return f"CREATE EXCEPTION {name} '{self.message}'"
        if self.kind == "domain":
            return f"CREATE DOMAIN {name} AS {self.datatype}"
        if self.kind == "role":
            return f"CREATE ROLE {name}"
        if self.kind == "collation":
            return f"CREATE COLLATION {name}\n   FOR UTF8\n   FROM UNICODE"
        if self.kind == "index":
            if self._expr:
                return f"CREATE INDEX {name} ON {self.table} COMPUTED BY ({self.query})"
            return f"CREATE INDEX {name} ON {self.table} ({','.join(self.segment_names)})"
        raise ValueError(self.kind)

    _COMMENT_KIND = {"table": "TABLE", "view": "VIEW", "procedure": "PROCEDURE",
                     "function": "FUNCTION", "package": "PACKAGE", "trigger": "TRIGGER",
                     "generator": "SEQUENCE", "exception": "EXCEPTION", "domain": "DOMAIN",
                     "role": "ROLE", "collation": "COLLATION", "index": "INDEX",
                     "external_function": "EXTERNAL FUNCTION"}

    def get_sql_for(self, action: str, **kw: Any) -> str:
        if action == "create":
            if kw.get("body"):
                return f"CREATE PACKAGE BODY {quoted(self.name)}\nAS\n{self.body}"
            base = self._create(bool(kw.get("no_code")))
            extra = ""
            if self.kind == "generator":
                if kw.get("value") is not None:
                    extra += f" START WITH {kw['value']}"
                if kw.get("increment") is not None:
                    extra += f" INCREMENT BY {kw['increment']}"
            return base + extra
        if action == "create_or_alter":
            return "CREATE OR ALTER" + self._create(False)[len("CREATE"):]
        if action == "recreate":
            return "RECREATE" + self.get_sql_for("create", **kw)[len("CREATE"):]
        if action == "declare":
            return (f"DECLARE EXTERNAL FUNCTION {quoted(self.name)}\n  INTEGER\n"
                    f"RETURNS INTEGER BY VALUE\nENTRY_POINT 'x' MODULE_NAME 'lib'")
        if action == "comment":
            kind = self._COMMENT_KIND[self.kind]
            text = (self.description or "").replace("'", "''")
            return f"COMMENT ON {kind} {quoted(self.name)} IS '{text}'"
        if action == "deactivate":
            return f"ALTER INDEX {quoted(self.name)} INACTIVE"
        raise ValueError(action)


class FCharset:
    def __init__(self, name: str, default_collation: str | None = None,
                 description: str | None = None) -> None:
        self.name = name
        self.description = description
        self.default_collation = FCharset(default_collation) if default_collation else None
        if self.default_collation is None:
            self.default_collation = FCharset.__new__(FCharset)
            self.default_collation.name = name
            self.default_collation.description = None

    def get_sql_for(self, action: str, **kw: Any) -> str:
        if action == "alter":
            return (f"ALTER CHARACTER SET {self.name} SET DEFAULT COLLATION "
                    f"{kw['collation'].name}")
        text = (self.description or "").replace("'", "''")
        return f"COMMENT ON CHARACTER SET {self.name} IS '{text}'"


class FSchema:
    def __init__(self, *, description: str | None = None, charset: str | None = "UTF8",
                 keywords: set[str] | None = None, owner: str | None = "SYSDBA",
                 **collections: list[Any]) -> None:
        for name in _COLLECTIONS:
            setattr(self, name, collections.get(name, []))
        self.description = description
        self.owner_name = owner
        self.default_character_set = FCharset(charset) if charset else None
        self._keywords = keywords or set()

    def is_keyword(self, ident: str) -> bool:
        return ident in self._keywords


# ------------------------------------------------------------------ the engine's double

from firebird.driver.types import DatabaseError, InterfaceError  # noqa: E402 — grouped with its use


def err(message: str = "boom", *, sqlstate: str | None = None, sqlcode: int | None = None,
        gds: tuple[int, ...] = ()) -> DatabaseError:
    """A real DatabaseError: the class imports with no Firebird client installed,
    so the engine is tested against the exception it will actually meet."""
    return DatabaseError(message, sqlstate=sqlstate, sqlcode=sqlcode, gds_codes=gds)


class FakeTx:
    """Records what was executed, and models durability.

    ``committed`` versus ``pending`` is the point: it is the only way to assert,
    without a database, *which* statements survive a phase rollback.

    ``fail`` maps a substring of the SQL either to an exception or to a callable
    ``(attempt) -> exception | None``, so a statement can fail the first N attempts
    and then succeed — which is how the fixed point is driven.
    """

    def __init__(self, fail: dict[str, Any] | None = None, fail_commit: str | None = None,
                 fail_begin: bool = False) -> None:
        self.fail = fail or {}
        self.fail_commit = fail_commit
        self.fail_begin = fail_begin
        self.log: list[str] = []
        self.committed: list[str] = []
        self.pending: list[str] = []
        self.attempts: dict[str, int] = {}
        self.active = False

    def begin(self) -> None:
        assert not self.active, "a transaction was begun while another was open"
        if self.fail_begin:
            raise err("cannot start a transaction")
        self.log.append("BEGIN")
        self.active = True

    def commit(self) -> None:
        assert self.active, "commit without a transaction"
        if self.fail_commit is not None and any(self.fail_commit in sql for sql in self.pending):
            self.active, self.pending = False, []
            self.log.append("COMMIT-FAILED")
            raise err("commit failed")
        self.committed += self.pending
        self.pending = []
        self.log.append("COMMIT")
        self.active = False

    def rollback(self) -> None:
        self.log.append("ROLLBACK")
        self.pending = []
        self.active = False

    def execute_immediate(self, sql: str) -> None:
        # Stricter than the driver, which would silently begin a transaction: the
        # engine must never rely on that.
        assert self.active, "statement executed outside a transaction"
        self.attempts[sql] = self.attempts.get(sql, 0) + 1
        self.log.append(sql)
        problem = self._resolve(sql, self.attempts[sql])
        if problem is not None:
            raise problem
        self.pending.append(sql)

    def _resolve(self, sql: str, attempt: int):
        for needle, outcome in self.fail.items():
            if needle in sql:
                return outcome(attempt) if callable(outcome) else outcome
        return None


class FakeInfo:
    """``con.info`` — the four scalars preflight reads."""

    def __init__(self, engine_version: float = 5.0, sql_dialect: int = 3,
                 charset: str = "UTF8", page_size: int = 8192) -> None:
        self.engine_version = engine_version
        self.sql_dialect = sql_dialect
        self.charset = charset
        self.page_size = page_size


class FakeCursor:
    def __init__(self, rows: list[tuple[str, str]], fail: BaseException | None = None) -> None:
        self._rows, self._fail = rows, fail
        self.executed: list[str] = []
        self.closed = False

    def execute(self, sql: str) -> None:
        self.executed.append(sql)
        if self._fail is not None:
            raise self._fail

    def __iter__(self):
        return iter(self._rows)

    def close(self) -> None:
        self.closed = True


class FakeTransaction:
    """A transaction manager, as ``con.transaction_manager()`` returns one."""

    def __init__(self, tpb: bytes, rows: list[tuple[str, str]] | None = None,
                 fail: BaseException | None = None) -> None:
        self.default_tpb = tpb
        self._rows = rows if rows is not None else []
        self._fail = fail
        self.cursors: list[FakeCursor] = []
        self.closed = False

    def cursor(self) -> FakeCursor:
        # The catalog query is a UNION over several tables; every cursor gets the
        # same scripted rows, and the second query (packages) gets none.
        rows, self._rows = self._rows, []
        cursor = FakeCursor(rows, self._fail)
        self.cursors.append(cursor)
        return cursor

    def close(self) -> None:
        self.closed = True


class FakeCon:
    """A connection: what db.probe and db.harden touch, and nothing else."""

    def __init__(self, *, info: FakeInfo | None = None, objects: list[tuple[str, str]] | None = None,
                 catalog_fails: BaseException | None = None, tx: Any = None) -> None:
        self.info = info or FakeInfo()
        self.default_tpb = b"driver-default"
        self._tra_qry = FakeTransaction(b"driver-default-wait")
        self._objects = objects or []
        self._catalog_fails = catalog_fails
        self._tx = tx
        self.tpbs: list[bytes] = []
        self.closed = False

    def transaction_manager(self, default_tpb: bytes | None = None, **kw: Any) -> Any:
        """The write transaction is the one the engine gets; a read one reads the catalog."""
        from fb_restore.db import WRITE_TPB

        self.tpbs.append(default_tpb or b"")
        if self._tx is not None and default_tpb == WRITE_TPB:
            return self._tx
        return FakeTransaction(default_tpb or b"", list(self._objects), self._catalog_fails)

    def close(self) -> None:
        self.closed = True
