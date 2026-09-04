"""Connecting to Firebird, and the transaction policy.

Every transaction is **read committed + record version + NO WAIT** — WAIT could
hang the process on a lock conflict, NO WAIT fails fast — and the one that
applies DDL is the only one that may write.

The driver does not default to any of that. A fresh connection carries
``default_tpb = tpb(Isolation.SNAPSHOT)``, and the internal *query* transaction
behind ``con.info`` is read committed but still WAIT (``lock_timeout=-1``). So
merely asking a connection for its character set can wait on a lock. :func:`harden`
replaces both, and it is a plain call rather than an import-time patch of somebody
else's module: unlike fb-dump, which has to reach into ``firebird.lib.schema``,
we own every transaction here.

One thing cannot be fixed after connecting: ``execute_immediate`` runs statements
with the *client* dialect, which is read from ``driver_config`` when the
connection is made and exposed read-only afterwards. A script that says
``SET SQL DIALECT 1`` therefore has to be honoured by :func:`set_client_dialect`
**before** :func:`connect`. That value is process-global; the tests reset it.

This is the only module that imports ``firebird.driver``. Everything above it
talks to the :class:`~fb_restore.engine.Tx` protocol, which is what lets the whole
engine be tested with no database and no client library.
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import Any

from firebird.driver import Isolation, TraAccessMode, driver_config
from firebird.driver import connect as _connect
from firebird.driver import tpb as _tpb

from . import log
from .config import Settings

#: The transaction that applies DDL. 03 09 0f 11 07 — read committed, record
#: version, WRITE, NO WAIT. Pinned byte for byte in the tests.
WRITE_TPB: bytes = _tpb(Isolation.READ_COMMITTED_RECORD_VERSION, lock_timeout=0,
                        access_mode=TraAccessMode.WRITE)
#: The same, for looking at the catalog before touching anything.
READ_TPB: bytes = _tpb(Isolation.READ_COMMITTED_RECORD_VERSION, lock_timeout=0,
                       access_mode=TraAccessMode.READ)

_ENGINE_MIN = 3.0

# One round trip that answers "is this database empty?". Three traps it is written
# around: RDB$SYSTEM_FLAG may be NULL and NULL means *user* (databases that began
# life on InterBase); RDB$FIELDS holds an auto-domain per table column, named
# RDB$nnn, which is not a user object; RDB$PACKAGES exists only from Firebird 3,
# which is why the engine version is checked first.
_OBJECTS_SQL = """
select 'table',     trim(r.rdb$relation_name)  from rdb$relations r
 where coalesce(r.rdb$system_flag,0)=0 and r.rdb$view_blr is null
union all
select 'view',      trim(r.rdb$relation_name)  from rdb$relations r
 where coalesce(r.rdb$system_flag,0)=0 and r.rdb$view_blr is not null
union all
select 'domain',    trim(f.rdb$field_name)     from rdb$fields f
 where coalesce(f.rdb$system_flag,0)=0 and f.rdb$field_name not starting with 'RDB$'
union all
select 'generator', trim(g.rdb$generator_name) from rdb$generators g
 where coalesce(g.rdb$system_flag,0)=0
union all
select 'exception', trim(e.rdb$exception_name) from rdb$exceptions e
 where coalesce(e.rdb$system_flag,0)=0
union all
select 'procedure', trim(p.rdb$procedure_name) from rdb$procedures p
 where coalesce(p.rdb$system_flag,0)=0
union all
select 'function',  trim(n.rdb$function_name)  from rdb$functions n
 where coalesce(n.rdb$system_flag,0)=0
union all
select 'trigger',   trim(t.rdb$trigger_name)   from rdb$triggers t
 where coalesce(t.rdb$system_flag,0)=0
union all
select 'index',     trim(i.rdb$index_name)     from rdb$indices i
 where coalesce(i.rdb$system_flag,0)=0
union all
select 'role',      trim(o.rdb$role_name)      from rdb$roles o
 where coalesce(o.rdb$system_flag,0)=0
union all
select 'collation', trim(c.rdb$collation_name) from rdb$collations c
 where coalesce(c.rdb$system_flag,0)=0
rows 21
"""
_PACKAGES_SQL = """
select 'package', trim(k.rdb$package_name) from rdb$packages k
 where coalesce(k.rdb$system_flag,0)=0
rows 21
"""


@dataclass(frozen=True)
class Target:
    """Everything fb-restore knows about the database it is about to write to."""

    dialect: int
    charset: str
    engine: float
    page_size: int
    objects: tuple[tuple[str, str], ...] = ()      # (kind, name), capped

    @property
    def empty(self) -> bool:
        return not self.objects


class ConnectError(Exception):
    """The target cannot be reached or is not usable."""


def set_client_dialect(dialect: int) -> None:
    """The dialect statements are sent with. Must be set before connecting."""
    driver_config.db_defaults.sql_dialect.value = dialect


def client_dialect() -> int:
    return int(driver_config.db_defaults.sql_dialect.value or 3)


def connect(settings: Settings) -> Any:
    """Open the connection. ``Any`` because the driver is not typed well enough
    to promise more, and this is the one module allowed to know that."""
    kwargs: dict[str, Any] = {"charset": settings.charset}
    if settings.user:
        kwargs["user"] = settings.user
    if settings.password:
        kwargs["password"] = settings.password
    if settings.role:
        kwargs["role"] = settings.role
    try:
        con = _connect(settings.database, **kwargs)
    except Exception as exc:  # noqa: BLE001 — every driver failure is one report
        raise ConnectError(f"cannot connect to {settings.database}: {exc}") from None
    harden(con)
    return con


def harden(con: Any) -> None:
    """Make every transaction on this connection NO WAIT.

    The driver's own defaults are SNAPSHOT/WAIT for the main transaction and
    read-committed/WAIT for the internal query transaction that answers
    ``con.info``. Both are replaced; a driver that no longer has the private one
    is not an error, only a debug note."""
    con.default_tpb = WRITE_TPB
    query = getattr(con, "_tra_qry", None)
    if query is None:
        log.debug("the driver has no internal query transaction to harden")
        return
    query.default_tpb = READ_TPB


def writer(con: Any) -> Any:
    """A transaction manager for applying DDL."""
    return con.transaction_manager(WRITE_TPB)


def reader(con: Any) -> Any:
    """A read-only transaction manager for looking at the catalog."""
    return con.transaction_manager(READ_TPB)


def probe(con: Any) -> Target:
    """Read what the target is, before writing anything to it."""
    info = con.info
    engine = float(getattr(info, "engine_version", 0.0) or 0.0)
    if engine and engine < _ENGINE_MIN:
        raise ConnectError(f"Firebird {engine} is out of scope; fb-restore needs 3.0 or newer")
    target = Target(
        dialect=int(getattr(info, "sql_dialect", 3) or 3),
        charset=str(getattr(info, "charset", "") or ""),
        engine=engine,
        page_size=int(getattr(info, "page_size", 0) or 0),
        objects=tuple(existing_objects(con, engine)),
    )
    log.debug(f"target: Firebird {target.engine}, dialect {target.dialect}, "
              f"charset {target.charset or '?'}, page size {target.page_size}")
    return target


def existing_objects(con: Any, engine: float = 0.0) -> list[tuple[str, str]]:
    """User objects already in the database, capped — the emptiness check.

    Read in a read-only NO WAIT transaction of our own, never through
    ``con.cursor()``, whose transaction is the driver's SNAPSHOT/WAIT default."""
    transaction = reader(con)
    try:
        found = _rows(transaction, _OBJECTS_SQL)
        if engine >= 3.0:
            found += _rows(transaction, _PACKAGES_SQL)
    finally:
        try:
            transaction.close()
        except Exception:  # noqa: BLE001 — closing a read transaction cannot fail usefully
            log.debug("could not close the catalog transaction")
    return found


def _rows(transaction: Any, sql: str) -> list[tuple[str, str]]:
    cursor = transaction.cursor()
    try:
        cursor.execute(sql)
        return [(str(kind), str(name)) for kind, name in cursor]
    except Exception as exc:  # noqa: BLE001 — a catalog we cannot read is infrastructure
        raise ConnectError(f"cannot read the catalog of the target: {exc}") from None
    finally:
        try:
            cursor.close()
        except Exception:  # noqa: BLE001
            log.debug("could not close the catalog cursor")


def close(con: Any) -> None:
    try:
        con.close()
    except Exception as exc:  # noqa: BLE001 — we are on the way out anyway
        log.debug(f"closing the connection failed: {exc}")
