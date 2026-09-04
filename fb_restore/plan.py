"""Turn the input into an apply order.

The whole point of the tool lives here: statements are classified, routine stubs
are inserted, and everything is sorted by :class:`~fb_restore.model.Phase` with a
stable sort — the same sort fb-dump's ``write_script`` does over the phases it
assigned while generating. Same input schema, same order out.

A tree is walked in fb-dump's own order first (the database file, then the
categories in ``CATEGORY_KEYS`` order, objects by name), so that the order inside
a phase matches too, not just the phases themselves.
"""

from __future__ import annotations

import sys
from dataclasses import dataclass, field
from typing import Sequence, TextIO

from . import log, select
from .classify import classify
from .model import CATEGORY_KEYS, Kind, Origin, Phase, Plan, Planned, Statement
from .render import render
from .script import SplitError, split
from .source import Input, Source
from .stubs import stub_for

STUB_MODES = ("auto", "always", "never")
_CATEGORY_ORDER = {key: i for i, key in enumerate(CATEGORY_KEYS)}


class PlanError(Exception):
    """The input cannot be turned into an apply order."""


@dataclass
class _File:
    """One source file after splitting: its statements and what it defines."""

    source: Source
    items: list[Planned] = field(default_factory=list)

    @property
    def order(self) -> tuple[int, int, str, str]:
        """fb-dump's walk order: the database file, then category, then object name.

        The name comes from the DDL, not the file name: ``safe_component`` mangles
        names on the way out, so the file name cannot be sorted on faithfully."""
        if self.source.database:
            return (0, 0, "", self.source.name)
        category = self.source.category or self._defined_kind()
        rank = _CATEGORY_ORDER.get(category, len(CATEGORY_KEYS))
        return (1, rank, self._defined_name(), self.source.name)

    def _defined(self) -> Planned | None:
        return next((p for p in self.items if p.stmt.kind is Kind.SQL and p.name), None)

    def _defined_kind(self) -> str:
        first = self._defined()
        return first.kind if first else ""

    def _defined_name(self) -> str:
        first = self._defined()
        return first.name if first else ""


def build(inp: Input, *, stubs: str = "auto", allow_unknown: bool = False,
          skip: frozenset[str] = frozenset(), names: Sequence[str] = (),
          type_key: str | None = None, with_database: bool = False) -> Plan:
    """Classify, order and complete the input.

    ``names``/``type_key`` narrow it to the files those objects are defined in;
    ``missing`` on the result names what was asked for and not found."""
    files = [_File(source) for source in inp.sources]
    for entry in files:
        try:
            result = split(entry.source.text, entry.source.name)
        except SplitError as exc:
            raise PlanError(str(exc)) from None
        for warning in result.warnings:
            log.warning(warning)
        entry.items = [_planned(stmt) for stmt in result.statements]

    if inp.tree:
        files.sort(key=lambda f: f.order)
    missing: tuple[str, ...] = ()
    if names or type_key is not None:
        files, missing = _narrow(files, names, type_key, with_database)
    items = [item for entry in files for item in entry.items]
    _refuse(items, allow_unknown)

    items = _recover_stubs(items)
    with_stubs = _add_stubs(items, stubs, tree=inp.tree)
    kept = [p for p in with_stubs if p.kind not in skip and _phase_name(p) not in skip]
    if skip:
        log.info(f"{len(with_stubs) - len(kept)} statement(s) skipped ({', '.join(sorted(skip))})")

    ordered = sorted(_renumber(kept), key=lambda p: p.sort_key)   # stable: input order inside a phase
    return Plan(tuple(ordered), dialect=_dialect(ordered), charset=_charset(ordered),
                missing=missing)


def _narrow(files: list[_File], names: Sequence[str], type_key: str | None,
            with_database: bool) -> tuple[list[_File], tuple[str, ...]]:
    """Keep only the files the requested objects live in.

    The database-level file is kept either way, but stripped to its directives
    unless ``--with-database``: its dialect and character set are what preflight
    compares against, while applying database-wide grants to somebody who asked
    for two tables would be a surprise."""
    chosen = select.keep(files, names, type_key)
    kept = list(chosen.kept)
    if chosen.database is not None:
        database = chosen.database
        if not with_database:
            directives = [item for item in database.items if not item.executable]
            dropped = len(database.items) - len(directives)
            if dropped:
                log.info(f"{database.source.name}: {dropped} database-level statement(s) left out; "
                         f"pass --with-database to apply them too")
            database = _File(database.source, directives)
        kept.insert(0, database)
    for name in chosen.missing:
        log.warning(f"not found in the tree: {name}")
    if names:
        log.info("a selected object's references to objects outside the selection cannot be "
                 "satisfied and will be reported as failures")
    return kept, tuple(chosen.missing)


def _planned(stmt: Statement) -> Planned:
    found = classify(stmt)
    return Planned(stmt, found.phase, found.kind, found.name, executable=_executable(stmt, found))


def _executable(stmt: Statement, found: object) -> bool:
    return bool(getattr(found, "executable", True)) and stmt.kind is Kind.SQL


def _phase_name(planned: Planned) -> str:
    return planned.phase.name.lower() if planned.phase is not None else ""


def _refuse(items: list[Planned], allow_unknown: bool) -> None:
    """Statements fb-restore will not order: forbidden ones always stop the run,
    unrecognised ones unless the caller takes responsibility for them."""
    forbidden, unknown = [], []
    for item in items:
        found = classify(item.stmt)
        if found.verdict == "forbidden":
            forbidden.append(f"{item.stmt.origin}: {found.reason}")
        elif found.verdict == "unknown":
            unknown.append(f"{item.stmt.origin}: {_excerpt(item.stmt.text)} ({found.reason})")
        elif found.reason:
            log.warning(f"{item.stmt.origin}: {found.reason}")
    if forbidden:
        raise PlanError("the input contains statements fb-restore will not apply:\n  "
                        + "\n  ".join(forbidden))
    if unknown and not allow_unknown:
        raise PlanError(f"{len(unknown)} statement(s) could not be classified; pass "
                        f"--allow-unknown to apply them last anyway:\n  " + "\n  ".join(unknown[:10]))
    for line in unknown:
        log.warning(f"applied last, not classified: {line}")


def _excerpt(text: str, width: int = 60) -> str:
    flat = " ".join(text.split())
    return flat if len(flat) <= width else flat[:width] + "…"


def _recover_stubs(items: list[Planned]) -> list[Planned]:
    """Recognise the header fb-dump's script already contains.

    A script defines every PSQL routine twice — header first, then the body — and
    the two are ordinary ``CREATE OR ALTER`` statements, indistinguishable by
    shape. Position tells them apart: the first of the two is the header, and it
    belongs in the stub phase, which is where fb-dump had it."""
    seen: dict[tuple[str, str], int] = {}
    for position, item in enumerate(items):
        if item.phase is Phase.ROUTINE and item.kind in ("procedure", "function") and item.name:
            key = (item.kind, item.name.upper())
            if key in seen:
                first = items[seen[key]]
                items[seen[key]] = Planned(first.stmt, Phase.ROUTINE_STUB, first.kind, first.name,
                                           first.executable, synthetic=False)
                del seen[key]
            else:
                seen[key] = position
    return items


def _add_stubs(items: list[Planned], mode: str, *, tree: bool) -> list[Planned]:
    """Insert a header-only copy of every PSQL routine, at the routine's own position."""
    if mode == "never" or (mode == "auto" and not tree):
        return items
    have = {(p.kind, p.name.upper()) for p in items if p.phase is Phase.ROUTINE_STUB}
    out: list[Planned] = []
    made = 0
    for item in items:
        if (item.kind, item.name.upper()) not in have:
            stub = stub_for(item)
            if stub is not None:
                out.append(Planned(stub, Phase.ROUTINE_STUB, item.kind, item.name, synthetic=True))
                made += 1
            elif item.phase is Phase.ROUTINE and item.kind in ("procedure", "function"):
                log.warning(f"{item.stmt.origin}: cannot find the body separator of "
                            f"{item.name or 'a routine'}; no stub was made — if it calls a routine "
                            f"defined later, the deferred retries will pick it up")
        out.append(item)
    if made:
        log.debug(f"{made} routine stub(s) synthesised")
    return out


def _renumber(items: list[Planned]) -> list[Planned]:
    """Give every statement its position in the whole input: failures report in that order."""
    out = []
    for index, item in enumerate(items):
        origin = Origin(item.stmt.origin.source, item.stmt.origin.line, index)
        stmt = Statement(item.stmt.text, item.stmt.psql, origin, item.stmt.kind,
                         item.stmt.recovered)
        out.append(Planned(stmt, item.phase, item.kind, item.name, item.executable, item.synthetic))
    return out


def _dialect(items: list[Planned]) -> int | None:
    for item in items:
        if item.kind == "dialect" and item.name.isdigit():
            return int(item.name)
    return None


def _charset(items: list[Planned]) -> str | None:
    return next((item.name for item in items if item.kind == "charset"), None)


def render_plan(plan: Plan) -> str:
    """The plan as a runnable script — the same shape fb-dump writes."""
    return render([(p.stmt.text, p.stmt.psql) for p in plan.statements])


def write_plan(plan: Plan, stream: TextIO | None = None) -> int:
    """Print the plan exactly as fb-dump prints its single script, trailing newline
    included: the two outputs are meant to be diffable."""
    print(render_plan(plan), file=stream or sys.stdout)
    return len(plan.statements)
