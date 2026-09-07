"""What the user reads while it runs, and afterwards.

Two rules shape all of it. **Never echo SQL**: forty thousand statements of it is
the dump again, so a failure shows the first line and nothing more. And **no
wall-clock anywhere**, not even in the summary — ``log.py`` says timestamps are
the caller's job, and the same reasoning applies to elapsed time (``time
fb-restore …``). The payoff is that two identical runs produce identical stderr,
which a test can assert.

The summary always ends by saying what is durable. fb-restore is atomic per
phase, not per run, and the one place it would be comfortable to soften that is
exactly the place it must not be.
"""

from __future__ import annotations

from pathlib import Path
from typing import Sequence

from . import log
from .db import Target
from .engine import Failure, Outcome
from .preflight import Finding
from .render import render

def findings(found: Sequence[Finding]) -> None:
    for item in found:
        (log.error if item.level == "error" else
         log.warning if item.level == "warning" else log.info)(item.text)


def rounds(number: int, pending: int, applied: int) -> None:
    log.info(f"Retry round {number}: {pending:,} pending, {applied:,} applied")


def summarise(out: Outcome, total: int) -> None:
    """The last word: what was applied, what was not, and what is durable now."""
    after = f" ({out.deferred_applied:,} after retry)" if out.deferred_applied else ""
    line = (f"Done: {out.applied:,}/{total:,} applied{after}, "
            f"{len(out.failures):,} failed; {len(out.phases_committed)} phase(s) committed")
    (log.info if out.ok else log.error)(line)

    if out.commit_failed is not None:
        name = out.commit_failed.name.lower() if out.commit_failed is not None else "?"
        log.warning(f"Committing phase '{name}' failed — Firebird finishes some metadata work at "
                    f"commit time, so the error belongs to the phase, not to one statement:")
        for line in out.commit_message.splitlines():
            log.warning(f"    {line}")
        log.warning(f"    the phase was replayed one statement at a time: {out.isolated:,} applied")
    if out.phase_rolled_back is not None:
        log.error(f"Phase '{out.phase_rolled_back.name.lower()}' failed and was rolled back.")
    if out.stopped_early:
        log.warning("Retrying was cut short by a limit, so some of the failures below might "
                    "have been resolvable.")
    if not out.ok and out.phases_committed and out.applied:
        # Only when something actually landed. A phase can commit an empty batch —
        # a one-statement run whose statement failed commits its phase all the same —
        # and telling the operator to drop a database that is still untouched is worse
        # than saying nothing.
        log.warning("The phases before it stay committed: the target is NOT empty any more.")
        log.warning("Drop and recreate it before running fb-restore again.")


def print_failures(out: Outcome, target: Target | None = None, max_errors: int = 20) -> None:
    """One block per failure: where, the verdict's evidence, then the engine's words."""
    if not out.failures:
        return
    shown = out.failures[:max_errors]
    log.error(f"{len(out.failures):,} statement(s) could not be applied:")
    for failure in shown:
        tries = f", tried {failure.attempts}x" if failure.attempts > 1 else ""
        detail = f" ({failure.evidence}{tries})" if failure.evidence else f" ({failure.verdict.value}{tries})"
        log.error(f"  {failure.where}{detail}")
        for line in failure.message.splitlines():
            log.error(f"    {line}")
        hint = _hint(failure, target)
        if hint:
            log.error(f"    hint: {hint}")
    if len(out.failures) > len(shown):
        log.error(f"  …and {len(out.failures) - len(shown):,} more; --write-failed FILE writes "
                  f"them all")


def _hint(failure: Failure, target: Target | None) -> str:
    """The two hints worth automating; everything else the engine says better.

    Matching on message text is fine here and nowhere else: a hint is advisory, and
    Firebird reports the key-size limit as a plain ``42000`` with no code of its
    own — the message is the only thing that distinguishes it."""
    message = failure.message.lower()
    if "key size exceeds" in message and target is not None and target.page_size:
        return (f"the target has page size {target.page_size}, which caps an index key at about "
                f"{target.page_size // 4} bytes; the source database was probably created with a "
                f"larger page size, or with a narrower default charset than "
                f"{target.charset or '?'}")
    if "transliterat" in message:
        return "the connection charset cannot represent this text; try --charset"
    return ""


def write_failed(path: str, failures: Sequence[Failure], *, source: str, database: str) -> int:
    """The statements that failed, as a script that can be run again.

    Rendered by the same renderer fb-dump uses, so ``SET TERM`` blocks are right
    and both ``isql -i`` and fb-restore itself accept the file. Each statement is
    preceded by its diagnosis as comments, which the renderer passes through and
    the splitter skips. No timestamp: two identical runs write identical files."""
    header = [f"-- Statements fb-restore could not apply.", f"-- Source:   {source}",
              f"-- Target:   {database}", "--"]
    items: list[tuple[str, bool]] = [("\n".join(header), False)]
    for failure in failures:
        note = [f"-- {failure.where}  [{failure.verdict.value}]"]
        note += [f"--   {line}" for line in failure.message.splitlines()]
        items.append(("\n".join(note), False))
        items.append((failure.planned.stmt.text, failure.planned.stmt.psql))
    text = render(items)
    if path == "-":
        print(text)
    else:
        target = Path(path)
        temporary = target.with_name(f".{target.name}.new")
        temporary.write_text(text, encoding="utf-8", newline="\n")
        temporary.replace(target)
        log.info(f"{len(failures):,} failed statement(s) written to {path}")
    return len(failures)
