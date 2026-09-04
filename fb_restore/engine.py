"""Applying the plan: one transaction per phase, retries until nothing improves.

The unit of durability is the **phase**. A phase is applied and committed as a
whole, so a failure leaves every earlier phase committed — fb-restore is atomic
per phase, not per run, and everything the user reads has to say so.

There are deliberately **no explicit savepoints**. Firebird already wraps every
statement in an implicit statement-level savepoint: a failed DDL statement leaves
no partial metadata and does not poison the transaction, so the behaviour an
explicit ``SAVEPOINT`` would buy is the behaviour we already have — at the cost
of one extra round trip per statement and an undo log grown by 40,000 named
savepoints. (This is where Firebird differs from PostgreSQL, where an error does
abort the transaction. The temptation to "add savepoints like everywhere else"
is why this paragraph is here.)

Retries happen twice over, and the difference matters:

* **inside the phase**, while progress is being made. Both ordering gaps fb-dump
  documents are intra-phase — a computed column referencing another table is
  ``TABLE``→``TABLE``, a view over a view is ``VIEW``→``VIEW`` — and fixing them
  where they happen keeps one real defect from dragging the object's keys,
  indices, comments and grants into the report behind it.
* **after every phase**, for what is genuinely cross-phase and for
  ``isc_obj_in_use``, which a retry in the *same* transaction can never fix.

The fixed point always terminates, but its work is quadratic, so two guards stand
in front of it: a round limit and a cap on how much may be deferred at all. If
five thousand statements fail, the problem is not ordering and retrying them
would only hammer the server.
"""

from __future__ import annotations

from collections import Counter
from dataclasses import dataclass, field
from itertools import groupby
from typing import Callable, Iterable, Protocol, Sequence

from . import log
from .errors import Verdict, classify, describe, evidence
from .model import LAST, Phase, Planned

RETRY_ROUNDS = 10          # real ordering gaps resolve in round 1 or 2; ten is generous
DEFER_CAP = 1000           # above this the problem is systematic, not ordering


class Tx(Protocol):
    """The only thing the engine knows about a database."""

    def begin(self) -> None: ...
    def execute_immediate(self, sql: str) -> None: ...
    def commit(self) -> None: ...
    def rollback(self) -> None: ...


@dataclass(frozen=True)
class Failure:
    """One statement that did not apply, and why."""

    planned: Planned
    verdict: Verdict
    message: str
    evidence: str
    attempts: int

    @property
    def where(self) -> str:
        what = f"{self.planned.kind} {self.planned.name}".strip()
        return f"{self.planned.stmt.origin}  {what}".rstrip()


@dataclass
class Outcome:
    """What the run did, in terms a report can print without asking again."""

    applied: int = 0
    deferred_applied: int = 0
    failures: list[Failure] = field(default_factory=list)
    phases_committed: list[Phase | None] = field(default_factory=list)
    phase_rolled_back: Phase | None = None
    commit_failed: Phase | None = None
    rounds: int = 0
    stopped_early: bool = False          # a guard cut the retries short
    fatal: Failure | None = None

    @property
    def ok(self) -> bool:
        return not self.failures and self.phase_rolled_back is None and self.commit_failed is None


class Engine:
    """Applies planned statements to whatever satisfies :class:`Tx`."""

    def __init__(self, tx: Tx, *, strict: bool = False, retry_rounds: int = RETRY_ROUNDS,
                 defer_cap: int = DEFER_CAP,
                 on_phase: Callable[[Phase | None, int, int, int], None] | None = None,
                 on_round: Callable[[int, int, int], None] | None = None,
                 on_statement: Callable[[Planned], None] | None = None) -> None:
        self.tx = tx
        self.strict = strict
        self.retry_rounds = max(1, retry_rounds)
        self.defer_cap = defer_cap
        self._on_phase = on_phase
        self._on_round = on_round
        self._on_statement = on_statement
        self._attempts: Counter[int] = Counter()

    # ------------------------------------------------------------------ public
    def apply(self, statements: Iterable[Planned]) -> Outcome:
        out = Outcome()
        deferred: list[tuple[Planned, Failure]] = []
        for phase, group in _phases(statements):
            self.tx.begin()
            done, leftover, fatal = self._sweep(group)
            if fatal is not None:
                self.tx.rollback()
                out.phase_rolled_back = phase
                out.fatal = fatal
                out.failures = _collect(deferred + leftover) + [fatal]
                return _sorted(out)
            try:
                self.tx.commit()
            except Exception as exc:  # noqa: BLE001 — a failed commit is its own kind of bad news
                out.commit_failed = phase
                out.fatal = _failure(done[-1] if done else group[0], exc, 1)
                out.failures = _collect(deferred + leftover) + [out.fatal]
                return _sorted(out)
            out.phases_committed.append(phase)
            out.applied += len(done)
            deferred += leftover
            if self._on_phase is not None:
                self._on_phase(phase, len(group), len(done), len(leftover))

        if deferred and not self.strict:
            resolved, remaining, out.rounds, out.stopped_early = self._drain(deferred)
            out.applied += resolved
            out.deferred_applied = resolved
            out.failures = remaining
        else:
            out.failures = _collect(deferred)
        return _sorted(out)

    # ------------------------------------------------------------------ inside one phase
    def _sweep(self, group: Sequence[Planned]) -> tuple[list[Planned], list[tuple[Planned, Failure]],
                                                        Failure | None]:
        """Apply a phase in its own transaction, retrying while it keeps improving."""
        pending = list(group)
        done: list[Planned] = []
        leftover: list[tuple[Planned, Failure]] = []
        rounds = 0
        while True:
            progressed: list[Planned] = []
            failed: list[tuple[Planned, Failure]] = []
            for item in pending:
                fail = self._execute(item)
                if fail is None:
                    progressed.append(item)
                    continue
                if self.strict or fail.verdict is Verdict.FATAL:
                    return done, leftover + failed, fail
                # IN_USE cannot improve inside the transaction that met it.
                (failed if fail.verdict is Verdict.RETRY else leftover).append((item, fail))
            done += progressed
            rounds += 1
            if not progressed or not failed or rounds >= self.retry_rounds \
                    or len(failed) > self.defer_cap:
                return done, leftover + failed, None
            pending = [item for item, _ in failed]

    # ------------------------------------------------------------------ after every phase
    def _drain(self, deferred: list[tuple[Planned, Failure]]
               ) -> tuple[int, list[Failure], int, bool]:
        """Retry what is left, one transaction per round, until nothing improves."""
        pending = [item for item, fail in deferred
                   if fail.verdict in (Verdict.RETRY, Verdict.IN_USE)]
        frozen = [fail for _, fail in deferred
                  if fail.verdict not in (Verdict.RETRY, Verdict.IN_USE)]
        last = {item.stmt.origin.index: fail for item, fail in deferred}
        resolved, rounds, stopped = 0, 0, False
        while pending:
            if rounds >= self.retry_rounds or len(pending) > self.defer_cap:
                stopped = True
                log.warning(f"{len(pending)} statement(s) still failing after {rounds} round(s); "
                            f"not retrying further")
                break
            rounds += 1
            self.tx.begin()
            progressed: list[Planned] = []
            failed: list[Planned] = []
            for item in pending:
                fail = self._execute(item)
                if fail is None:
                    progressed.append(item)
                elif fail.verdict is Verdict.FATAL:
                    self.tx.rollback()
                    remaining = [last[i.stmt.origin.index] for i in pending if i is not item]
                    return resolved, frozen + [fail] + remaining, rounds, True
                else:
                    failed.append(item)
                    last[item.stmt.origin.index] = fail
            self.tx.commit()
            resolved += len(progressed)
            if self._on_round is not None:
                self._on_round(rounds, len(pending), len(progressed))
            if not progressed:
                break
            pending = failed
        return resolved, frozen + [last[i.stmt.origin.index] for i in pending], rounds, stopped

    # ------------------------------------------------------------------ one statement
    def _execute(self, item: Planned) -> Failure | None:
        index = item.stmt.origin.index
        self._attempts[index] += 1
        if self._on_statement is not None:
            self._on_statement(item)
        try:
            self.tx.execute_immediate(item.stmt.text)
        except Exception as exc:  # noqa: BLE001 — every engine error is one bare class
            return _failure(item, exc, self._attempts[index])
        return None


def _failure(item: Planned, exc: BaseException, attempts: int) -> Failure:
    return Failure(item, classify(exc), describe(exc), evidence(exc), attempts)


def _phases(statements: Iterable[Planned]) -> list[tuple[Phase | None, list[Planned]]]:
    """Executable statements grouped by phase, in the plan's own order.

    Client-side directives and comments never reach the server: ``SET SQL DIALECT``
    is an isql command the engine rejects, and a comment is not a statement."""
    runnable = [p for p in statements if p.executable]
    return [(None if key == LAST else Phase(key), list(group))
            for key, group in groupby(runnable, key=lambda p: p.sort_key)]


def _collect(pairs: list[tuple[Planned, Failure]]) -> list[Failure]:
    return [fail for _, fail in pairs]


def _sorted(out: Outcome) -> Outcome:
    """Failures in the order they were written, not the order they were tried."""
    out.failures.sort(key=lambda f: f.planned.stmt.origin.index)
    return out
