"""What is checked before the first statement is sent.

Cheapest and most destructive first: the input is fully parsed before anything
touches the database, and the database is looked at before anything is written to
it. Two judgement calls are worth stating, because both could plausibly go the
other way:

**A dialect mismatch is fatal.** Dialect 1 changes what double quotes mean (a
string literal, not an identifier) and what ``DATE`` is (a timestamp). Applying
dialect-3 DDL to a dialect-1 database does not fail loudly — it succeeds
*differently*, which is worse. ``--force`` downgrades it to a warning, because
migrating a database from dialect 1 to 3 is a thing people do on purpose.

**A character-set mismatch is only ever a warning.** Restoring a WIN1251 dump
into a UTF8 database is the most common deliberate migration there is, and where
it genuinely breaks — index key sizes — it breaks loudly on its own and gets a
pointed hint in the failure report. Making it fatal would put ``--force`` in
every command line, which is how ``--force`` stops meaning anything.
"""

from __future__ import annotations

from dataclasses import dataclass

from .db import Target
from .model import Plan

ERROR, WARNING, INFO = "error", "warning", "info"


@dataclass(frozen=True)
class Finding:
    level: str
    text: str

    @property
    def fatal(self) -> bool:
        return self.level == ERROR


def inspect(plan: Plan, target: Target, *, force: bool = False) -> list[Finding]:
    """Everything worth saying about applying this plan to this target."""
    out: list[Finding] = []
    out.append(Finding(INFO, f"Target: Firebird {target.engine or '?'}, dialect {target.dialect}, "
                              f"default charset {target.charset or '?'}, "
                              f"page size {target.page_size or '?'}"))
    out += _dialect(plan, target, force)
    out += _charset(plan, target)
    out += _emptiness(target, force)
    return out


def _dialect(plan: Plan, target: Target, force: bool) -> list[Finding]:
    wanted = plan.dialect
    if wanted is None or wanted == target.dialect:
        return []
    if target.dialect < wanted:
        text = (f"the input is dialect {wanted}, the target is dialect {target.dialect}: "
                f"a dialect-{target.dialect} database cannot hold it")
        return [Finding(WARNING if force else ERROR,
                        text + (" (--force given, continuing)" if force else
                                " — recreate the target, or pass --force"))]
    return [Finding(WARNING, f"the input came from dialect {wanted}; the target is dialect "
                             f"{target.dialect}")]


def _charset(plan: Plan, target: Target) -> list[Finding]:
    wanted = plan.charset
    if not wanted or not target.charset or wanted.upper() == target.charset.upper():
        return []
    return [Finding(WARNING, f"the input came from a {wanted} database, the target's default is "
                             f"{target.charset}: columns declared without CHARACTER SET will take "
                             f"{target.charset}, and index key sizes change with it")]


def _emptiness(target: Target, force: bool) -> list[Finding]:
    if target.empty:
        return [Finding(INFO, "the target is empty")]
    listed = ", ".join(f"{kind} {name}" for kind, name in target.objects[:5])
    more = "…" if len(target.objects) > 5 else ""
    text = f"the target already holds user objects: {listed}{more}"
    if force:
        return [Finding(WARNING, text + " — --force given; objects that already exist will keep "
                                        "their old definition")]
    return [Finding(ERROR, text + " — fb-restore is written for an empty database; drop and "
                                  "recreate it, or pass --force")]
