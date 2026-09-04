"""Shared data types.

``Phase`` is copied verbatim from fb-dump (fb_dump/model.py): it is the contract
between the two tools, and fb-restore's whole job is to put statements back in
that order. Do not edit it here — tests/test_contract.py compares it with the
installed fb-dump and fails when they drift.

Everything else describes what fb-restore reads: a ``Statement`` is one runnable
statement with the file and line it came from, a ``Planned`` statement adds the
phase it was classified into, and a ``Plan`` is the whole input in apply order.
"""

from __future__ import annotations

from dataclasses import dataclass
from enum import IntEnum, StrEnum

# Category keys of a dump tree, in the order fb-dump walks them. Copied from
# fb_dump.layout.CATEGORY_KEYS; a tree is read in this order so that the plan
# matches the single script fb-dump would have written for the same schema.
CATEGORY_KEYS: tuple[str, ...] = (
    "role", "collation", "external_function", "generator", "exception", "domain",
    "table", "index", "function", "view", "procedure", "package", "trigger",
)

# What --type accepts, from fb-dump's own aliases: the same words its --list prints.
TYPE_ALIASES: dict[str, str] = {
    **{key: key for key in CATEGORY_KEYS},
    "external-function": "external_function", "udf": "external_function",
    "sequence": "generator", "proc": "procedure",
}


class Phase(IntEnum):
    """Where a statement belongs in an *apply* order.

    The tree ignores this — a file keeps its object's own order (definition,
    comments, grants). It matters only for the single-script output, which is
    sorted by phase so the result can be executed against an empty database.

    The order encodes what depends on what: a foreign key needs both tables and
    the referenced primary key; a routine body needs everything it calls, which
    is why every routine is first created as a header with an empty body
    (``ROUTINE_STUB``) — that breaks call cycles without a dependency graph.
    DDL and database triggers come last because, once created, they fire on
    every statement that follows.
    """

    DIALECT = 0          # SET SQL DIALECT, the charset comment
    ROLE = 1             # grantees everywhere, depend on nothing
    COLLATION = 2
    CHARACTER_SET = 3    # ALTER CHARACTER SET ... SET DEFAULT COLLATION
    UDF = 4              # DECLARE EXTERNAL FUNCTION
    GENERATOR = 5
    EXCEPTION = 6
    DOMAIN = 7           # column types depend on domains
    TABLE = 8            # emitted without PK/UNIQUE, so tables never reference each other
    TABLE_ALTER = 9      # identity, SQL SECURITY
    KEY = 10             # PRIMARY KEY, UNIQUE — a foreign key needs them
    ROUTINE_STUB = 11    # headers with empty bodies, package headers, external routines
    CHECK = 12           # a CHECK expression may call a routine, hence after the stubs
    FOREIGN_KEY = 13     # after every table and key exists
    INDEX = 14           # an expression index may call a routine too
    INDEX_STATE = 15     # ALTER INDEX ... INACTIVE
    VIEW = 16            # may use routines, hence after the stubs
    ROUTINE = 17         # real bodies, any order — every callee exists as a stub
    TRIGGER = 18         # bodies may call routines
    TRIGGER_DDL = 19     # fires on subsequent DDL, so dead last among definitions
    COMMENT = 20
    GRANT = 21           # grantees may be roles, users or PSQL objects


# Sort key of a statement with no phase: after everything fb-dump can emit. Not a
# member of Phase — the enum stays byte-identical to fb-dump's.
LAST = len(Phase)


class Kind(StrEnum):
    """What a chunk of the input is."""

    SQL = "sql"              # executable
    COMMENT = "comment"      # a "--" line: printed, never sent to the server
    DIRECTIVE = "directive"  # a client-side command (SET TERM, SET SQL DIALECT, isql)


@dataclass(frozen=True, slots=True)
class Origin:
    """Where a statement came from. ``index`` is its position over the whole input
    and is the statement's identity: failures are reported in that order."""

    source: str          # "07_TABLES/ACCOUNT.sql" | "schema.sql" | "<stdin>"
    line: int            # 1-based line of the first character
    index: int = 0

    def __str__(self) -> str:
        return f"{self.source}:{self.line}"


@dataclass(frozen=True, slots=True)
class Statement:
    """One statement, terminator removed, exactly as ``render`` wants it back."""

    text: str
    psql: bool                    # was inside a SET TERM block (or recovered as one)
    origin: Origin
    kind: Kind = Kind.SQL
    recovered: bool = False       # body reconstructed without a SET TERM block


@dataclass(frozen=True, slots=True)
class Planned:
    """A statement with the phase it was classified into."""

    stmt: Statement
    phase: Phase | None           # None: nothing in the table matched
    kind: str = ""                # a CATEGORY_KEYS value, or "dialect"/"dml"/…
    name: str = ""                # object name as written
    executable: bool = True       # False for client-side directives and comments
    synthetic: bool = False       # a stub fb-restore made up

    @property
    def sort_key(self) -> int:
        return LAST if self.phase is None else int(self.phase)


@dataclass(frozen=True)
class Plan:
    """The whole input, in apply order."""

    statements: tuple[Planned, ...]
    dialect: int | None = None      # from SET SQL DIALECT n
    charset: str | None = None      # from "-- Default character set: X"
    missing: tuple[str, ...] = ()   # names asked for that the input does not define

    def executable(self) -> tuple[Planned, ...]:
        return tuple(p for p in self.statements if p.executable)
