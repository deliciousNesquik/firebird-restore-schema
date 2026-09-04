"""Applying part of a tree: which files the named objects live in.

Selection is always **whole files**. A file is the complete definition of its
object — that is fb-dump's central invariant — so applying half of one is never
right, and a table's file brings its constraints, comments and grants with it.

Matching a requested name is a two-step affair, and the order matters. The file
name is only ever a *candidate*: fb-dump puts every object name through
``safe_component``, which replaces the characters a file system rejects, so
``A/B`` and ``A_B`` end up in the same file. The match is then confirmed against
the object name recovered from the DDL inside — that one is the real identifier,
including its case and its slashes.

Dependencies are not resolved, deliberately. A selected table's foreign key to a
table outside the selection cannot succeed, and no amount of retrying will make
it: it is reported, and the run ends incomplete. Working out what else an object
needs is a question about the schema, not about applying files, and fb-dump
leaves it out of scope for the same reason.
"""

from __future__ import annotations

from dataclasses import dataclass, field
from typing import Generic, Protocol, Sequence, TypeVar

from . import log
from .model import TYPE_ALIASES, Kind, Planned
from .source import Source, safe_component


class Selectable(Protocol):
    """One source file with its statements already classified."""

    @property
    def source(self) -> Source: ...

    @property
    def items(self) -> list[Planned]: ...


#: The caller keeps its own file type; selection only reads the two properties.
S = TypeVar("S", bound=Selectable)


@dataclass
class Selection(Generic[S]):
    kept: list[S] = field(default_factory=list)
    missing: list[str] = field(default_factory=list)
    database: S | None = None                # kept aside: preflight still needs its dialect


def resolve_type(alias: str) -> str:
    """A ``--type`` value as a category key."""
    key = TYPE_ALIASES.get(alias.strip().lower())
    if key is None:
        raise KeyError(alias)
    return key


def keep(files: Sequence[S], names: Sequence[str], type_key: str | None) -> Selection[S]:
    """The files the named objects are defined in, in the tree's own order."""
    out: Selection[S] = Selection()
    chosen: dict[int, S] = {}
    for entry in files:
        if entry.source.database:
            out.database = entry

    for requested in names:
        found = _match(files, requested, type_key)
        if not found:
            out.missing.append(requested)
            continue
        kinds = sorted({kind for _, kind, _ in found})
        if len(kinds) > 1:
            log.info(f"{requested!r} matched several categories: {', '.join(kinds)}")
        for entry, _, why in found:
            if why == "file name":
                log.warning(f"{requested!r} matched {entry.source.name} by file name; the object "
                            f"there is {_defined_name(entry)!r}")
            chosen.setdefault(id(entry), entry)

    out.kept = [entry for entry in files if id(entry) in chosen]
    return out


def _match(files: Sequence[S], requested: str,
           type_key: str | None) -> list[tuple[S, str, str]]:
    """Files that define ``requested``: (file, category, how it was matched)."""
    wanted = requested.strip()
    upper = wanted.upper()
    stem = safe_component(wanted)
    out: list[tuple[S, str, str]] = []
    for entry in files:
        if entry.source.database:
            continue
        for item in entry.items:
            if item.stmt.kind is not Kind.SQL or not item.name:
                continue
            if type_key is not None and item.kind != type_key:
                continue
            if item.name == wanted or item.name.upper() == upper:
                out.append((entry, item.kind, "DDL"))
                break
        else:
            # No object of that name inside; the file name may still be the one a
            # reader of the tree would type, because safe_component mangled it.
            if _stem_matches(entry.source.name, stem) and _type_ok(entry, type_key):
                out.append((entry, entry.source.category or _defined_kind(entry), "file name"))
    return out


def _stem_matches(path: str, stem: str) -> bool:
    name = path.rsplit("/", 1)[-1]
    head = name.split(".", 1)[0]
    return head == stem or head.upper() == stem.upper()


def _type_ok(entry: Selectable, type_key: str | None) -> bool:
    if type_key is None:
        return True
    return (entry.source.category or _defined_kind(entry)) == type_key


def _defined(entry: Selectable) -> Planned | None:
    return next((p for p in entry.items if p.stmt.kind is Kind.SQL and p.name), None)


def _defined_kind(entry: Selectable) -> str:
    found = _defined(entry)
    return found.kind if found else ""


def _defined_name(entry: Selectable) -> str:
    found = _defined(entry)
    return found.name if found else ""
