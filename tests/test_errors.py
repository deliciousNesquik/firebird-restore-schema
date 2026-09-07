"""Verdicts, and the numbers behind them."""

from __future__ import annotations

import pytest
from fakes import err

from fb_restore import isc
from fb_restore.errors import Verdict, classify, describe, evidence


@pytest.mark.parametrize("exception, verdict", [
    # Nothing recognised: retry, and let the fixed point decide. This is the
    # default on purpose — a missed "not found" code costs one attempt, a missed
    # fatal code costs a doomed run.
    (err("something new"), Verdict.RETRY),
    (err("Table unknown", sqlstate="42S02"), Verdict.RETRY),
    (err("already exists", sqlstate="42S01"), Verdict.EXISTS),
    (err("index already exists", sqlstate="42S11"), Verdict.EXISTS),
    (err("connection lost", sqlstate="08006"), Verdict.FATAL),
    (err("not authorised", sqlstate="28000"), Verdict.FATAL),
    (err("serialization", sqlstate="40001"), Verdict.FATAL),
    (err("not supported", sqlstate="0A000"), Verdict.HOPELESS),
    (err("key size", sqlstate="54000"), Verdict.HOPELESS),
    (err("in use", gds=(isc.CODES["isc_obj_in_use"],)), Verdict.IN_USE),
    (err("no permission", gds=(isc.CODES["isc_no_priv"],)), Verdict.FATAL),
    (err("gone", gds=(isc.CODES["isc_network_error"],)), Verdict.FATAL),
    (err("duplicate", gds=(isc.CODES["isc_no_dup"],)), Verdict.HOPELESS),
    # The umbrella code says nothing on its own, so it must not decide anything.
    (err("unsuccessful metadata update", gds=(isc.CODES["isc_no_meta_update"],)), Verdict.RETRY),
    # A real error carries several codes; the interesting one is rarely first.
    (err("x", gds=(isc.CODES["isc_dsql_error"], isc.CODES["isc_obj_in_use"])), Verdict.IN_USE),
])
def test_verdicts(exception, verdict):
    assert classify(exception) == verdict


def test_a_driver_side_error_is_fatal():
    from firebird.driver.types import InterfaceError
    assert classify(InterfaceError("the driver is unhappy")) is Verdict.FATAL


def test_an_exception_carrying_nothing_at_all_is_still_classified():
    assert classify(RuntimeError("no attributes here")) is Verdict.RETRY


def test_the_engines_own_words_are_kept_unchanged():
    assert describe(err("Dynamic SQL Error\n-SQL error code = -204")) == \
        "Dynamic SQL Error\n-SQL error code = -204"


def test_the_evidence_names_the_codes_it_knows():
    text = evidence(err("x", sqlstate="42S02", sqlcode=-204,
                        gds=(isc.CODES["isc_dsql_error"], 999)))
    assert "SQLSTATE 42S02" in text and "SQLCODE -204" in text
    assert "isc_dsql_error" in text and "999" not in text
    assert evidence(err("x")) == ""


# ------------------------------------------------------------------ the code table

def test_every_code_is_a_well_formed_isc_code():
    """One mistyped digit is caught here; a whole line copied off by one is caught
    by the excerpt test below."""
    for symbol, code, _ in isc.TABLE:
        assert isc.is_jrd(code), symbol
        assert 0 < isc.number(code) < isc.BLOCK, symbol


def test_the_table_has_no_duplicates_and_names_its_codes():
    codes = [code for _, code, _ in isc.TABLE]
    assert len(codes) == len(set(codes))
    assert isc.name_of(isc.CODES["isc_obj_in_use"]) == "isc_obj_in_use"
    assert isc.name_of(1) == "1"


def test_the_sets_do_not_overlap():
    assert not (isc.FATAL & isc.IN_USE) and not (isc.FATAL & isc.HOPELESS)
    assert not (isc.IN_USE & isc.HOPELESS)


def test_the_table_matches_the_upstream_header(iberror_excerpt):
    """tests/data/iberror_excerpt.h holds the lines these numbers were read from.
    Reviewing it against Firebird's own header is a one-time job; this keeps it
    from drifting afterwards."""
    for symbol, code, _ in isc.TABLE:
        assert iberror_excerpt.get(symbol) == code, symbol


# ------------------------------------------------------------------ captured from a live restore

#: Real ``(sqlstate, sqlcode, gds_codes)`` triples, copied from a restore of a
#: 34,654-statement schema onto Firebird 5.0. Until this ran, the table in isc.py
#: was a list written from memory; these are what the engine actually sends.
CAPTURED: list[tuple[str, tuple[str, int, tuple[int, ...]], Verdict]] = [
    ("ALTER TABLE on a table that does not exist",
     ("42S02", -607, (isc.CODES["isc_no_meta_update"], isc.CODES["isc_sqlerr"])), Verdict.RETRY),
    ("CREATE INDEX naming columns that do not exist",
     ("42000", -607, (isc.CODES["isc_no_meta_update"],)), Verdict.RETRY),
    ("key size exceeds implementation restriction",
     ("42000", -607, (isc.CODES["isc_no_meta_update"],)), Verdict.RETRY),
    ("a syntax error in a CREATE TABLE",
     ("42000", -104, (isc.CODES["isc_dsql_error"], isc.CODES["isc_sqlerr"])), Verdict.HOPELESS),
    ("a syntax error in a procedure header",
     ("42000", -104, (isc.CODES["isc_dsql_error"], isc.CODES["isc_sqlerr"],
                      isc.CODES["isc_random"])), Verdict.HOPELESS),
    ("a malformed parameter list (defaults must be last)",
     ("42000", -204, (isc.CODES["isc_dsql_error"], isc.CODES["isc_sqlerr"])), Verdict.RETRY),
    # Captured against a live server with a second session holding an uncommitted
    # CREATE TABLE for the same name. Under NO WAIT the engine does not report this
    # as isc_lock_conflict but as a unique-key violation on RDB$RELATIONS, and three
    # of the four codes are not in isc.TABLE at all — which is exactly the case the
    # inverted classification is for: retrying is right, because once the other
    # transaction ends the statement either succeeds or says "already exists".
    ("a table another session created and has not committed",
     ("23000", -607, (isc.CODES["isc_no_meta_update"], 336397286, 335544665, 335545072)),
     Verdict.RETRY),
]


@pytest.mark.parametrize("what, triple, verdict", CAPTURED, ids=[c[0] for c in CAPTURED])
def test_what_a_real_server_sent(what, triple, verdict):
    state, code, gds = triple
    assert classify(err(what, sqlstate=state, sqlcode=code, gds=gds)) == verdict


def test_the_umbrella_code_really_does_carry_everything():
    """isc_no_meta_update turned up on a missing table, on unknown index columns and
    on an oversized key — three different situations. It cannot decide anything on
    its own, which is why it has no verdict in the table."""
    seen = {triple[2] for _, triple, _ in CAPTURED if isc.CODES["isc_no_meta_update"] in triple[2]}
    assert len(seen) > 1
    assert isc.CODES["isc_no_meta_update"] not in isc.FATAL | isc.IN_USE | isc.HOPELESS


def test_a_syntax_error_is_not_retried():
    """Three of the six failures on the live run were syntax errors, each tried
    twice for nothing."""
    assert classify(err("Token unknown", sqlstate="42000", sqlcode=-104)) is Verdict.HOPELESS
    # …while its neighbour is used for "Table unknown" too, so it keeps its chance.
    assert classify(err("Table unknown", sqlstate="42000", sqlcode=-204)) is Verdict.RETRY
