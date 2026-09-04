"""The transaction policy, and what is read before anything is written."""

from __future__ import annotations

import pytest
from fakes import FakeCon, FakeInfo, err

from fb_restore import db
from fb_restore.config import Settings


def settings(**kw) -> Settings:
    return Settings(database=kw.get("database", "localhost:/tmp/t.fdb"), user=kw.get("user"),
                    password=kw.get("password"), role=kw.get("role"),
                    charset=kw.get("charset", "UTF8"))


# ------------------------------------------------------------------ the org rule

def test_the_write_transaction_is_read_committed_record_version_write_no_wait():
    """Pinned to the five bytes, because this is the one rule that must not drift:
    the last byte is 07 (NO WAIT); 06 would be WAIT and could hang the process."""
    # 03 = read committed, 09/08 = WRITE/READ, 0f 11 = record version, 07 = NO WAIT
    assert db.WRITE_TPB == bytes.fromhex("03090f1107")
    assert db.READ_TPB == bytes.fromhex("03080f1107")
    assert db.WRITE_TPB[-1] == 0x07 and db.READ_TPB[-1] == 0x07


def test_hardening_replaces_both_transactions_the_driver_ships():
    """A fresh connection is SNAPSHOT/WAIT for the main transaction and
    read-committed/WAIT for the internal one behind con.info — so merely asking a
    connection for its charset can wait on a lock."""
    con = FakeCon()
    assert con.default_tpb != db.WRITE_TPB and con._tra_qry.default_tpb != db.READ_TPB
    db.harden(con)
    assert con.default_tpb == db.WRITE_TPB
    assert con._tra_qry.default_tpb == db.READ_TPB


def test_hardening_survives_a_driver_without_the_private_transaction(capsys):
    class Bare:
        default_tpb = b""

    bare = Bare()
    db.harden(bare)
    assert bare.default_tpb == db.WRITE_TPB


def test_the_engine_gets_a_write_transaction_and_the_catalog_a_read_one():
    con = FakeCon()
    assert db.writer(con).default_tpb == db.WRITE_TPB
    assert db.reader(con).default_tpb == db.READ_TPB


# ------------------------------------------------------------------ the client dialect

def test_the_client_dialect_is_process_global_and_settable():
    """It is read when the connection is made and read-only afterwards, so the
    input's SET SQL DIALECT has to be applied before connecting."""
    db.set_client_dialect(1)
    assert db.client_dialect() == 1
    db.set_client_dialect(3)
    assert db.client_dialect() == 3


# ------------------------------------------------------------------ probing

def test_probe_reads_the_target_and_finds_it_empty():
    target = db.probe(FakeCon())
    assert (target.dialect, target.charset, target.engine, target.page_size) == \
        (3, "UTF8", 5.0, 8192)
    assert target.empty and target.objects == ()


def test_probe_lists_what_is_already_there():
    con = FakeCon(objects=[("table", "ACCOUNT"), ("view", "V_X")])
    target = db.probe(con)
    assert not target.empty
    assert target.objects == (("table", "ACCOUNT"), ("view", "V_X"))


def test_the_catalog_is_read_in_a_read_only_transaction_of_our_own():
    con = FakeCon(objects=[("table", "T")])
    db.probe(con)
    assert con.tpbs and all(tpb == db.READ_TPB for tpb in con.tpbs)


def test_firebird_2_is_out_of_scope():
    with pytest.raises(db.ConnectError, match="out of scope"):
        db.probe(FakeCon(info=FakeInfo(engine_version=2.5)))


def test_a_catalog_that_cannot_be_read_is_infrastructure():
    con = FakeCon(catalog_fails=err("no permission"))
    with pytest.raises(db.ConnectError, match="cannot read the catalog"):
        db.probe(con)


def test_probe_asks_for_packages_only_where_they_exist():
    con = FakeCon(info=FakeInfo(engine_version=3.0))
    db.probe(con)
    con3 = FakeCon(info=FakeInfo(engine_version=2.9999))
    with pytest.raises(db.ConnectError):
        db.probe(con3)


# ------------------------------------------------------------------ connecting

def test_connect_passes_only_what_was_given(monkeypatch):
    seen = {}

    def fake_connect(dsn, **kw):
        seen.update(dsn=dsn, **kw)
        return FakeCon()

    monkeypatch.setattr(db, "_connect", fake_connect)
    con = db.connect(settings(user="SYSDBA", password="x", role="RDB$ADMIN", charset="WIN1251"))
    assert seen == {"dsn": "localhost:/tmp/t.fdb", "user": "SYSDBA", "password": "x",
                    "role": "RDB$ADMIN", "charset": "WIN1251"}
    assert con.default_tpb == db.WRITE_TPB          # hardened on the way out

    seen.clear()
    db.connect(settings())
    # Nothing invented: what was not given is not passed, so the client's own
    # ISC_USER/ISC_PASSWORD still apply.
    assert set(seen) == {"dsn", "charset"}


def test_a_connection_that_cannot_be_made_is_reported_not_raised(monkeypatch):
    monkeypatch.setattr(db, "_connect",
                        lambda dsn, **kw: (_ for _ in ()).throw(err("no such database")))
    with pytest.raises(db.ConnectError, match="cannot connect to"):
        db.connect(settings())


def test_closing_never_raises(capsys):
    class Stubborn:
        def close(self):
            raise err("already gone")

    db.close(Stubborn())        # a failure on the way out is a debug note, not a crash
