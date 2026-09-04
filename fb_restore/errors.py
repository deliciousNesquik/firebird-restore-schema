"""What a failed statement means.

Every engine error arrives as one bare ``DatabaseError``: the driver's typed
subclasses (``OperationalError`` and friends) are never raised, so the class says
nothing and the numbers say everything.

The classification is deliberately inverted: **anything not known to be fatal is
retried.** Enumerating every "the object does not exist yet" code is impossible
from here — the driver ships none — but the fixed point in the engine disposes of
a statement that cannot succeed anyway, so a code we fail to recognise costs one
extra attempt. Getting the *fatal* set right is what matters, because a missed
fatal is a doomed run hammering a dead connection.

SQLSTATE is the primary evidence: it is standardised, the driver exposes it, and
it needs no pinned number. The ISC codes refine it where Firebird funnels half of
DDL into ``42000``.

There is deliberately **no matching on message text** anywhere. It is version and
locale dependent, and it is the obvious shortcut, so this paragraph exists to
stop it being added later.
"""

from __future__ import annotations

from enum import Enum

from . import isc

# SQLSTATE classes that decide on their own.
_FATAL_STATES = ("08", "28", "40")          # connection, authorization, serialization
_HOPELESS_STATES = ("0A", "54")             # feature not supported, limit exceeded
_EXISTS_STATES = ("42S01", "42S11", "42S21")  # table / index / column already exists

# SQLCODE -104 is a syntax error: an unknown token does not become known on the
# second try. Observed on a real restore, where three such statements were retried
# for nothing. Its neighbour -204 stays retryable on purpose — Firebird uses it
# both for "Table unknown" and for genuinely malformed DDL.
_HOPELESS_SQLCODES = (-104,)


class Verdict(Enum):
    """What to do with a statement that failed."""

    FATAL = "fatal"          # stop: nothing later can succeed either
    IN_USE = "in use"        # retry, but only in a later transaction
    RETRY = "retry"          # probably an ordering problem; try again while progress is made
    EXISTS = "exists"        # the object is already there; retrying changes nothing
    HOPELESS = "hopeless"    # the statement itself is wrong for this database


def classify(exc: BaseException) -> Verdict:
    """The verdict for one failure."""
    if type(exc).__name__ == "InterfaceError":
        return Verdict.FATAL                 # raised by the driver, not by the engine
    codes = frozenset(getattr(exc, "gds_codes", None) or ())
    state = str(getattr(exc, "sqlstate", None) or "")
    if codes & isc.FATAL or state[:2] in _FATAL_STATES:
        return Verdict.FATAL
    if codes & isc.IN_USE:
        return Verdict.IN_USE
    if state in _EXISTS_STATES:
        return Verdict.EXISTS
    if codes & isc.HOPELESS or state[:2] in _HOPELESS_STATES:
        return Verdict.HOPELESS
    if getattr(exc, "sqlcode", None) in _HOPELESS_SQLCODES:
        return Verdict.HOPELESS
    return Verdict.RETRY


def describe(exc: BaseException) -> str:
    """The engine's own words, unchanged: it says it better than we could."""
    text = str(exc.args[0]) if exc.args else str(exc)
    return text.strip()


def evidence(exc: BaseException) -> str:
    """The numbers behind the verdict, for the failure report."""
    parts = []
    state = getattr(exc, "sqlstate", None)
    if state:
        parts.append(f"SQLSTATE {state}")
    code = getattr(exc, "sqlcode", None)
    if code:
        parts.append(f"SQLCODE {code}")
    codes = getattr(exc, "gds_codes", None) or ()
    known = [isc.name_of(c) for c in codes if c in isc.CODES.values()]
    if known:
        parts.append(", ".join(known))
    return "; ".join(parts)
