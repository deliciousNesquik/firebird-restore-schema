"""The command line: modes, exit codes and what reaches stdout."""

from __future__ import annotations

import io
import sys

import pytest
from fakes import FakeCon, FakeTx, err

from fb_restore import cli, isc


def script(tmp_path, text: str = "CREATE TABLE T (A INT);\n"):
    path = tmp_path / "schema.sql"
    path.write_text(text)
    return str(path)


def test_plan_prints_the_script_and_says_nothing_on_stdout_else(tmp_path, capsys):
    assert cli.main(["--plan", script(tmp_path)]) == cli.EXIT_OK
    out, err = capsys.readouterr()
    assert out == "CREATE TABLE T (A INT);\n\n"
    assert "1 statement(s) in 1 phase(s)" in err


def test_plan_reads_stdin(monkeypatch, capsys):
    monkeypatch.setattr("sys.stdin", io.StringIO("CREATE TABLE T (A INT);\n"))
    assert cli.main(["--plan", "-"]) == cli.EXIT_OK
    assert capsys.readouterr().out == "CREATE TABLE T (A INT);\n\n"


def test_plan_needs_no_driver_at_all(tmp_path):
    """--plan is advertised as offline; the deferred import of fb_restore.db makes
    that literally true on a machine with no Firebird client."""
    import subprocess
    code = ("import sys; from fb_restore.cli import main;"
            f"assert main(['--plan', {script(tmp_path)!r}]) == 0;"
            "assert 'fb_restore.db' not in sys.modules, sorted(sys.modules)")
    done = subprocess.run([sys.executable, "-c", code], capture_output=True, text=True)
    assert done.returncode == 0, done.stderr


def test_a_missing_source_is_a_usage_error(capsys):
    assert cli.main(["--plan", "/nope/nothing.sql"]) == cli.EXIT_USAGE
    assert "neither a file" in capsys.readouterr().err


def test_unreadable_input_is_infrastructure_not_usage(tmp_path, capsys):
    path = tmp_path / "bad.sql"
    path.write_bytes(b"CREATE TABLE T (A CHAR(1) DEFAULT '\xff');\n")
    assert cli.main(["--plan", str(path)]) == cli.EXIT_INFRA
    assert "cannot decode" in capsys.readouterr().err


def test_input_fb_restore_refuses_to_order(tmp_path, capsys):
    assert cli.main(["--plan", script(tmp_path, "DROP TABLE T;\n")]) == cli.EXIT_USAGE
    assert "never drops anything" in capsys.readouterr().err


def test_an_empty_input_is_an_incomplete_result(tmp_path, capsys):
    assert cli.main(["--plan", script(tmp_path, "\n\n")]) == cli.EXIT_PARTIAL
    assert "no statements" in capsys.readouterr().err


def test_skip_takes_a_list(tmp_path, capsys):
    source = script(tmp_path, "CREATE TABLE T (A INT);\nGRANT SELECT ON T TO U;\n")
    assert cli.main(["--plan", "--skip", "grant, comment", source]) == cli.EXIT_OK
    assert "GRANT" not in capsys.readouterr().out


def test_quiet_and_verbose(tmp_path, capsys):
    source = script(tmp_path)
    cli.main(["--plan", "-q", source])
    assert capsys.readouterr().err == ""
    cli.main(["--plan", "-v", source])
    assert "statement(s)" in capsys.readouterr().err


def test_allow_unknown_is_opt_in(tmp_path, capsys):
    source = script(tmp_path, "CREATE TABLE T (A INT);\nGIBBERISH;\n")
    assert cli.main(["--plan", source]) == cli.EXIT_USAGE
    assert cli.main(["--plan", "--allow-unknown", source]) == cli.EXIT_OK
    assert "GIBBERISH" in capsys.readouterr().out


def test_an_unexpected_failure_is_reported_not_raised(tmp_path, monkeypatch, capsys):
    monkeypatch.setattr(cli.planner, "build",
                        lambda *a, **kw: (_ for _ in ()).throw(RuntimeError("boom")))
    assert cli.main(["--plan", "-v", script(tmp_path)]) == cli.EXIT_INFRA
    assert "RuntimeError: boom" in capsys.readouterr().err


def test_version_and_help_exit_cleanly(capsys):
    for flag in ("--version", "--help"):
        with pytest.raises(SystemExit) as caught:
            cli.main([flag])
        assert caught.value.code == 0


# ------------------------------------------------------------------ the restore path

def connected(monkeypatch, tx=None, **kw):
    """Point the CLI at a fake connection instead of a database."""
    from fb_restore import db
    con = FakeCon(tx=tx or FakeTx(), **kw)
    monkeypatch.setattr(db, "connect", lambda settings: con)
    monkeypatch.setenv("FB_DATABASE", "localhost:/tmp/t.fdb")
    return con


def test_a_clean_restore(tmp_path, monkeypatch, capsys):
    tx = FakeTx()
    connected(monkeypatch, tx)
    source = script(tmp_path, "CREATE TABLE T (A INT);\nGRANT SELECT ON T TO U;\n")
    assert cli.main([source]) == cli.EXIT_OK
    assert tx.committed == ["CREATE TABLE T (A INT)", "GRANT SELECT ON T TO U"]
    err = capsys.readouterr().err
    assert "Connecting (read committed, NO WAIT)" in err
    assert "the target is empty" in err
    assert "Done: 2/2 applied, 0 failed; 2 phase(s) committed" in err


def test_the_dialect_is_set_before_connecting(tmp_path, monkeypatch):
    from fb_restore import db
    order = []
    monkeypatch.setattr(db, "set_client_dialect", lambda n: order.append(("dialect", n)))
    con = FakeCon(tx=FakeTx())
    monkeypatch.setattr(db, "connect", lambda settings: (order.append(("connect", None)), con)[1])
    monkeypatch.setenv("FB_DATABASE", "x")
    cli.main([script(tmp_path, "SET SQL DIALECT 3;\nCREATE TABLE T (A INT);\n")])
    assert order == [("dialect", 3), ("connect", None)]


def test_a_target_that_is_not_empty_stops_before_anything_is_sent(tmp_path, monkeypatch, capsys):
    tx = FakeTx()
    connected(monkeypatch, tx, objects=[("table", "ACCOUNT")])
    assert cli.main([script(tmp_path)]) == cli.EXIT_INFRA
    assert tx.log == [] and "already holds user objects" in capsys.readouterr().err


def test_force_gets_past_the_preflight(tmp_path, monkeypatch, capsys):
    tx = FakeTx()
    connected(monkeypatch, tx, objects=[("table", "ACCOUNT")])
    assert cli.main(["--force", script(tmp_path)]) == cli.EXIT_OK
    assert tx.committed == ["CREATE TABLE T (A INT)"]


def test_a_connection_that_cannot_be_made_is_exit_1(tmp_path, monkeypatch, capsys):
    from fb_restore import db
    monkeypatch.setenv("FB_DATABASE", "nowhere")
    monkeypatch.setattr(db, "connect",
                        lambda settings: (_ for _ in ()).throw(db.ConnectError("no such database")))
    assert cli.main([script(tmp_path)]) == cli.EXIT_INFRA
    assert "no such database" in capsys.readouterr().err


def test_no_database_given_is_a_usage_error(tmp_path, monkeypatch, capsys):
    monkeypatch.delenv("FB_DATABASE", raising=False)
    assert cli.main([script(tmp_path)]) == cli.EXIT_USAGE
    assert "no database given" in capsys.readouterr().err


def test_statements_left_unapplied_are_exit_3(tmp_path, monkeypatch, capsys):
    tx = FakeTx(fail={"GRANT": err("no such user", sqlstate="42S22")})
    connected(monkeypatch, tx)
    source = script(tmp_path, "CREATE TABLE T (A INT);\nGRANT SELECT ON T TO U;\n")
    assert cli.main([source]) == cli.EXIT_PARTIAL
    err_text = capsys.readouterr().err
    assert "1 statement(s) could not be applied" in err_text
    assert "no such user" in err_text


def test_a_fatal_engine_error_is_exit_1(tmp_path, monkeypatch, capsys):
    tx = FakeTx(fail={"CREATE": err("gone", gds=(isc.CODES["isc_network_error"],))})
    connected(monkeypatch, tx)
    assert cli.main([script(tmp_path)]) == cli.EXIT_INFRA
    assert "rolled back" in capsys.readouterr().err


def test_a_failed_commit_is_replayed_and_what_is_left_decides_the_code(tmp_path, monkeypatch,
                                                                       capsys):
    connected(monkeypatch, FakeTx(fail_commit="CREATE"))
    # The replay cannot save this one statement, so the result is incomplete —
    # not "infrastructure": the database is in a known state.
    assert cli.main([script(tmp_path)]) == cli.EXIT_PARTIAL
    text = capsys.readouterr().err
    assert "Committing phase 'table' failed" in text and "table T" in text


def test_strict_is_passed_through(tmp_path, monkeypatch, capsys):
    tx = FakeTx(fail={"GRANT": err("later", sqlstate="42S02")})
    connected(monkeypatch, tx)
    source = script(tmp_path, "CREATE TABLE T (A INT);\nGRANT SELECT ON T TO U;\n")
    assert cli.main(["--strict", source]) == cli.EXIT_PARTIAL
    assert tx.log.count("ROLLBACK") == 1
    assert "(strict)" in capsys.readouterr().err


def test_write_failed_produces_a_file(tmp_path, monkeypatch, capsys):
    connected(monkeypatch, FakeTx(fail={"GRANT": err("nope", sqlstate="42S22")}))
    out = tmp_path / "failed.sql"
    source = script(tmp_path, "CREATE TABLE T (A INT);\nGRANT SELECT ON T TO U;\n")
    assert cli.main(["--write-failed", str(out), source]) == cli.EXIT_PARTIAL
    assert "GRANT SELECT ON T TO U;" in out.read_text()


def test_the_connection_is_closed_even_when_it_fails(tmp_path, monkeypatch):
    con = connected(monkeypatch, FakeTx(fail_commit="CREATE"))
    cli.main([script(tmp_path)])
    assert con.closed


def test_an_interruption_says_what_happened(tmp_path, monkeypatch, capsys):
    from fb_restore import db
    connected(monkeypatch, FakeTx())
    monkeypatch.setattr(db, "probe", lambda con: (_ for _ in ()).throw(KeyboardInterrupt()))
    assert cli.main([script(tmp_path)]) == cli.EXIT_INFRA
    assert "Interrupted" in capsys.readouterr().err


def test_progress_is_reported_per_phase(tmp_path, monkeypatch, capsys):
    connected(monkeypatch, FakeTx())
    source = script(tmp_path, "CREATE TABLE T (A INT);\nGRANT SELECT ON T TO U;\n")
    cli.main([source])
    err_text = capsys.readouterr().err
    assert "[ 1/2] table" in err_text and "[ 2/2] grant" in err_text


def test_verbose_names_every_statement_but_never_its_sql(tmp_path, monkeypatch, capsys):
    connected(monkeypatch, FakeTx())
    cli.main(["-v", script(tmp_path, "CREATE TABLE SECRET_T (A INT);\n")])
    err_text = capsys.readouterr().err
    assert "table SECRET_T" in err_text and "CREATE TABLE SECRET_T" not in err_text


@pytest.mark.parametrize("argv", [
    ["--plan", "--strict"], ["--plan", "--force"], ["--plan", "--write-failed", "x.sql"],
    ["--retry-rounds", "0"], ["--max-errors", "-1"],
])
def test_usage_errors(tmp_path, argv, capsys):
    with pytest.raises(SystemExit) as caught:
        cli.main([*argv, script(tmp_path)])
    assert caught.value.code == cli.EXIT_USAGE


def test_write_failed_refuses_to_overwrite_the_input(tmp_path):
    source = script(tmp_path)
    with pytest.raises(SystemExit) as caught:
        cli.main(["--write-failed", source, source])
    assert caught.value.code == cli.EXIT_USAGE


def test_two_identical_runs_produce_identical_diagnostics(tmp_path, monkeypatch, capsys):
    """No timestamps, no elapsed time: the output is data, not a log."""
    source = script(tmp_path, "CREATE TABLE T (A INT);\nGRANT SELECT ON T TO U;\n")
    connected(monkeypatch, FakeTx())
    cli.main([source])
    first = capsys.readouterr().err
    connected(monkeypatch, FakeTx())
    cli.main([source])
    assert capsys.readouterr().err == first


# ------------------------------------------------------------------ selection

def sample_tree(tmp_path):
    root = tmp_path / "schema"
    (root / "07_TABLES").mkdir(parents=True)
    (root / ".fb-dump.toml").write_text(
        'version = 1\ndatabase = "DATABASE.sql"\n\n[dirs]\ntable = "07_TABLES"\n')
    (root / "DATABASE.sql").write_text("SET SQL DIALECT 3;\n\nGRANT CREATE TABLE TO USER JOE;\n")
    (root / "07_TABLES/ACCOUNT.sql").write_text("CREATE TABLE ACCOUNT (ID INT);\n")
    (root / "07_TABLES/CUSTOMER.sql").write_text("CREATE TABLE CUSTOMER (ID INT);\n")
    return str(root)


def test_a_name_applies_only_its_own_file(tmp_path, monkeypatch, capsys):
    tx = FakeTx()
    connected(monkeypatch, tx)
    assert cli.main([sample_tree(tmp_path), "ACCOUNT"]) == cli.EXIT_OK
    assert tx.committed == ["CREATE TABLE ACCOUNT (ID INT)"]


def test_a_name_that_is_not_in_the_tree_is_exit_3(tmp_path, monkeypatch, capsys):
    connected(monkeypatch, FakeTx())
    assert cli.main([sample_tree(tmp_path), "ACCOUNT", "NOPE"]) == cli.EXIT_PARTIAL
    assert "not found in the tree: NOPE" in capsys.readouterr().err


def test_with_database_applies_the_database_file_too(tmp_path, monkeypatch):
    tx = FakeTx()
    connected(monkeypatch, tx)
    cli.main(["--with-database", sample_tree(tmp_path), "ACCOUNT"])
    assert "GRANT CREATE TABLE TO USER JOE" in tx.committed


def test_selection_needs_a_tree(tmp_path, capsys):
    with pytest.raises(SystemExit) as caught:
        cli.main([script(tmp_path), "ACCOUNT"])
    assert caught.value.code == cli.EXIT_USAGE
    assert "need a tree directory" in capsys.readouterr().err


def test_with_database_without_names_is_a_usage_error(tmp_path):
    with pytest.raises(SystemExit) as caught:
        cli.main(["--with-database", sample_tree(tmp_path)])
    assert caught.value.code == cli.EXIT_USAGE


def test_type_narrows_a_plan(tmp_path, capsys):
    assert cli.main(["--plan", "--type", "table", sample_tree(tmp_path), "ACCOUNT"]) == cli.EXIT_OK
    # SET SQL DIALECT stays: it is never executed, and preflight compares it with
    # the target. The database file's grant is gone, the other table is gone.
    assert capsys.readouterr().out == "SET SQL DIALECT 3;\n\nCREATE TABLE ACCOUNT (ID INT);\n\n"


def test_a_missing_name_makes_even_a_plan_incomplete(tmp_path, capsys):
    assert cli.main(["--plan", sample_tree(tmp_path), "NOPE"]) == cli.EXIT_PARTIAL
