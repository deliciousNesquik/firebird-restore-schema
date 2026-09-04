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
        """Where to look in the input. A synthesised header carries its routine's
        own origin, so without saying so the report shows two identical lines for
        one file — as it did on a real restore."""
        what = f"{self.planned.kind} {self.planned.name}".strip()
        if self.planned.synthetic:
            what += " (header)"
        return f"{self.planned.stmt.origin}  {what}".rstrip()


@dataclass
class Outcome:
    """What the run did, in terms a report can print without asking again."""

    applied: int = 0
    deferred_applied: int = 0
    isolated: int = 0                    # applied one at a time after a commit failed
    failures: list[Failure] = field(default_factory=list)
    phases_committed: list[Phase | None] = field(default_factory=list)
    phase_rolled_back: Phase | None = None
    commit_failed: Phase | None = None
    commit_message: str = ""             # the engine's words about the commit itself
    commit_evidence: str = ""
    rounds: int = 0
    stopped_early: bool = False          # a guard cut the retries short
    fatal: Failure | None = None

    @property
    def ok(self) -> bool:
        """A commit that failed is not on its own a failure: the phase is replayed
        one statement at a time, and if that leaves nothing broken, everything the
        input asked for is in the database."""
        return not self.failures and self.phase_rolled_back is None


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
        final: list[Failure] = []          # found by replaying a phase whose commit failed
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
            except Exception as exc:  # noqa: BLE001 — a commit carries work the statements deferred
                # Firebird finishes some metadata work at commit time: an index whose
                # key turns out to be too long fails here, not where it was created.
                # So the error belongs to the phase, not to whichever statement ran
                # last, and blaming that one would send the reader to an innocent
                # file. Replaying the phase one statement at a time is what finds
                # the real culprit — and it applies everything else on the way.
                out.commit_failed = phase
                out.commit_message, out.commit_evidence = describe(exc), evidence(exc)
                log.warning(f"committing phase '{_name(phase)}' failed; replaying it one "
                            f"statement at a time to find the cause")
                applied, broken, fatal = self._isolate(done)
                out.applied += applied
                out.isolated += applied
                final += broken
                if fatal is not None:
                    out.fatal = fatal
                    out.failures = _collect(deferred + leftover) + final + [fatal]
                    return _sorted(out)
                out.phases_committed.append(phase)
                deferred += leftover
                if self._on_phase is not None:
                    self._on_phase(phase, len(group), applied, len(leftover) + len(broken))
                continue
            out.phases_committed.append(phase)
            out.applied += len(done)
            deferred += leftover
            if self._on_phase is not None:
                self._on_phase(phase, len(group), len(done), len(leftover))

        if deferred and not self.strict:
            resolved, remaining, out.rounds, out.stopped_early = self._drain(deferred)
            out.applied += resolved
            out.deferred_applied = resolved
            out.failures = final + remaining
        else:
            out.failures = final + _collect(deferred)
        return _sorted(out)

    # ------------------------------------------------------------------ after a failed commit
    def _isolate(self, group: Sequence[Planned]) -> tuple[int, list[Failure], Failure | None]:
        """Replay a phase with one transaction per statement.

        A commit that fails takes the whole phase with it, so this is not a retry
        of leftovers but a second pass over what had succeeded — the only way to
        say *which* statement the server objected to. A statement that reports it
        already exists survived the failed commit; that is information, not a
        problem, and it is reported as such."""
        self._quiet_rollback()
        applied, broken = 0, []
        for item in group:
            self.tx.begin()
            fail = self._execute(item)
            if fail is not None:
                self._quiet_rollback()
                if fail.verdict is Verdict.FATAL:
                    return applied, broken, fail
                broken.append(fail)
                continue
            try:
                self.tx.commit()
                applied += 1
            except Exception as exc:  # noqa: BLE001 — now it is this statement's own fault
                self._quiet_rollback()
                broken.append(_failure(item, exc, self._attempts[item.stmt.origin.index]))
        return applied, broken, None

    def _quiet_rollback(self) -> None:
        """After a failed commit the transaction is nobody's friend; get rid of it."""
        try:
            self.tx.rollback()
        except Exception:  # noqa: BLE001
            log.debug("could not roll back after a failed commit")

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


def _name(phase: Phase | None) -> str:
    return phase.name.lower() if phase is not None else "unclassified"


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
