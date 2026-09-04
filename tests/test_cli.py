"""The command line: modes, exit codes and what reaches stdout."""

from __future__ import annotations

import io

import pytest

from fb_restore import cli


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


def test_the_apply_path_is_not_pretending_to_exist(tmp_path, capsys):
    with pytest.raises(SystemExit) as caught:
        cli.main([script(tmp_path)])
    assert caught.value.code == cli.EXIT_USAGE
    assert "only builds the plan" in capsys.readouterr().err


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
