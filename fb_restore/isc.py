"""The Firebird error codes fb-restore recognises.

``firebird-driver`` ships no symbolic constants for engine errors — it hands over
a bare ``DatabaseError`` carrying numbers — so the few codes worth naming are
written down here.

**Nothing in the engine depends on this table being complete.** Retrying is the
default and the fixed point disposes of a statement that cannot succeed, so a
missing code costs one extra attempt. Only the ``FATAL`` set has to be right, and
even there SQLSTATE catches connection loss and authentication on its own.

Every code here is in the JRD block — ``0x14000000`` plus the ordinal in
``iberror.h`` — so ``code - BASE`` is that ordinal and must stay inside the
14-bit range the block reserves. How Firebird encodes the *other* facilities is
deliberately not modelled: we would be guessing, and none of these codes need it.
``tests/data/iberror_excerpt.h`` holds the upstream lines the table was read
from, and a test compares the two.
"""

from __future__ import annotations

BASE = 0x14000000                      # 335544320
BLOCK = 0x4000                         # ordinals the JRD block reserves

#: (symbol, code, verdict) — the verdict names a set in errors.py, "" means the
#: code carries no verdict of its own and only appears in messages.
TABLE: tuple[tuple[str, int, str], ...] = (
    ("isc_bug_check", 335544333, "fatal"),          # the engine hit its own assertion
    ("isc_db_corrupt", 335544335, "fatal"),
    ("isc_deadlock", 335544336, "fatal"),           # under NO WAIT somebody else is writing
    ("isc_io_error", 335544344, "fatal"),
    ("isc_lock_conflict", 335544345, "fatal"),      # NO WAIT fired: concurrent DDL on the target
    ("isc_no_dup", 335544349, "hopeless"),          # duplicate key while building a unique index
    ("isc_no_meta_update", 335544351, ""),          # the umbrella: on its own it says nothing
    ("isc_no_priv", 335544352, "fatal"),            # the user cannot do DDL; that never improves
    ("isc_read_only_trans", 335544361, "fatal"),    # would mean our own TPB is wrong
    ("isc_unavailable", 335544375, "fatal"),
    ("isc_random", 335544382, ""),                  # free-form text carrier
    ("isc_sqlerr", 335544436, ""),                  # "SQL error code = @1"
    ("isc_obj_in_use", 335544453, "in_use"),        # a retry in the same transaction cannot help
    ("isc_login", 335544472, "fatal"),
    ("isc_dsql_error", 335544569, ""),              # "Dynamic SQL Error" prefix
    ("isc_network_error", 335544721, "fatal"),
    ("isc_shutdown", 335544741, "fatal"),
    ("isc_att_shutdown", 335544856, "fatal"),
)

CODES: dict[str, int] = {symbol: code for symbol, code, _ in TABLE}


def _set(name: str) -> frozenset[int]:
    return frozenset(code for _, code, verdict in TABLE if verdict == name)


FATAL = _set("fatal")
IN_USE = _set("in_use")
HOPELESS = _set("hopeless")


def number(code: int) -> int:
    """The code's ordinal in ``iberror.h``."""
    return code - BASE


def is_jrd(code: int) -> bool:
    return BASE <= code < BASE + BLOCK


def name_of(code: int) -> str:
    """The symbol for a code, or its number, so a report is readable either way."""
    for symbol, known, _ in TABLE:
        if known == code:
            return symbol
    return str(code)
