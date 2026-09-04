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
