"""Where the statements come from: a tree, a script file, or stdin.

A tree written by fb-dump carries ``.fb-dump.toml`` — its layout. fb-restore
reads only what it needs from it (which directory holds which category, what the
database-level file is called), because that is what turns a directory of files
back into the order fb-dump would have written as one script.

The manifest is deliberately *not* trusted for object names: fb-dump puts every
name through ``safe_component``, which replaces characters a file system rejects,
so a file name is a hint and the DDL inside is the truth.
"""

from __future__ import annotations

import sys
import tomllib
from dataclasses import dataclass, field
from pathlib import Path

from .model import CATEGORY_KEYS

_UNSAFE_CHARS = set('/\\:*?"<>|')
_RESERVED_STEMS = ({"CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"}
                   | {f"COM{i}" for i in range(1, 10)} | {f"LPT{i}" for i in range(1, 10)})

MANIFEST = ".fb-dump.toml"
LAYOUT_VERSION = 1
STDIN = "-"


def safe_component(name: str) -> str:
    """What fb-dump makes of an object name when it becomes a file name.

    Copied from ``fb_dump.layout`` (tests/test_contract.py compares them), because
    matching a requested name against a file name has to go through exactly the
    same transformation. It is lossy — ``A/B`` and ``A_B`` land on the same file —
    which is why a match is only ever a candidate until the DDL confirms it.
    """
    safe = "".join("_" if (ch in _UNSAFE_CHARS or ord(ch) < 32) else ch for ch in name.strip())
    safe = safe.rstrip(". ") or "_"
    if safe.split(".", 1)[0].upper() in _RESERVED_STEMS:
        safe += "_"
    return safe


class SourceError(Exception):
    """The input cannot be read or is not shaped like fb-dump output."""


@dataclass(frozen=True)
class Manifest:
    """The parts of ``.fb-dump.toml`` a consumer needs."""

    dirs: dict[str, str]
    database: str

    def category_of(self, relative: Path) -> str:
        """Which category a file in the tree belongs to, by its directory.

        Empty when the directory belongs to more than one category — nothing in the
        format forbids that, and the ``flat`` preset does exactly it."""
        directory = relative.parent.as_posix()
        directory = "" if directory == "." else directory
        matches = [key for key, mapped in self.dirs.items() if mapped == directory]
        # The `flat` preset maps every category to the tree root, so the directory
        # identifies nothing; the object's own DDL does.
        return matches[0] if len(matches) == 1 else ""


@dataclass(frozen=True)
class Source:
    """One file of the input, read but not yet split."""

    name: str                 # path relative to the tree, or the file name, or "<stdin>"
    text: str
    category: str = ""        # from the manifest; "" when unknown
    database: bool = False    # the tree's database-level file


@dataclass
class Input:
    sources: list[Source] = field(default_factory=list)
    tree: bool = False
    warnings: list[str] = field(default_factory=list)


def read(spec: str, *, encoding: str = "utf-8-sig") -> Input:
    """Read a tree directory, a script file, or stdin (``-``)."""
    if spec == STDIN:
        return Input([Source("<stdin>", _normalise(sys.stdin.read()))])
    path = Path(spec)
    if path.is_dir():
        return _read_tree(path, encoding)
    if path.is_file():
        return Input([Source(path.name, _read_text(path, encoding))])
    raise SourceError(f"{spec} is neither a file, a directory, nor - for stdin")


def _normalise(text: str) -> str:
    return text.lstrip("﻿")


def _read_text(path: Path, encoding: str) -> str:
    try:
        return path.read_text(encoding=encoding)
    except UnicodeDecodeError as exc:
        raise SourceError(f"{path}: cannot decode as {encoding} ({exc.reason}); "
                          f"pass --encoding") from None
    except OSError as exc:
        raise SourceError(f"{path}: {exc.strerror}") from None


def load_manifest(tree: Path) -> Manifest | None:
    """The tree's layout, or None when there is no manifest."""
    marker = tree / MANIFEST
    if not marker.is_file():
        return None
    try:
        data = tomllib.loads(marker.read_text(encoding="utf-8-sig"))
    except (tomllib.TOMLDecodeError, OSError) as exc:
        raise SourceError(f"{marker}: {exc}") from None
    version = data.get("version", LAYOUT_VERSION)
    if version != LAYOUT_VERSION:
        raise SourceError(f"{marker}: layout version {version!r} is not supported by this "
                          f"fb-restore (expected {LAYOUT_VERSION})")
    dirs = data.get("dirs", {})
    if not isinstance(dirs, dict) or any(k not in CATEGORY_KEYS for k in dirs):
        raise SourceError(f"{marker}: [dirs] must map known categories to directories")
    database = data.get("database", "DATABASE.sql")
    if not isinstance(database, str) or not database:
        raise SourceError(f"{marker}: database must be a file name")
    return Manifest({k: str(v) for k, v in dirs.items()}, database)


def _read_tree(tree: Path, encoding: str) -> Input:
    manifest = load_manifest(tree)
    result = Input(tree=True)
    if manifest is None:
        result.warnings.append(f"{tree} has no {MANIFEST}: reading every .sql file and taking "
                               f"each object's category from its DDL")
    files = sorted(p for p in tree.rglob("*.sql") if p.is_file())
    if not files:
        raise SourceError(f"{tree} contains no .sql files")
    for path in files:
        relative = path.relative_to(tree)
        category = manifest.category_of(relative) if manifest else ""
        database = manifest is not None and relative.as_posix() == manifest.database
        result.sources.append(Source(relative.as_posix(), _read_text(path, encoding),
                                     category, database))
    known = set(manifest.dirs.values()) if manifest else set()
    unclaimed = [s.name for s in result.sources
                 if not s.database and _directory(s.name) not in known]
    if manifest is not None and unclaimed:
        result.warnings.append(f"{len(unclaimed)} file(s) the layout does not account for will be "
                               f"applied last: {', '.join(sorted(unclaimed)[:3])}"
                               f"{'…' if len(unclaimed) > 3 else ''}")
    return result


def _directory(name: str) -> str:
    head, _, _ = name.rpartition("/")
    return head
