"""What the user reads: the summary, the failure blocks, and the re-runnable file."""

from __future__ import annotations

from fakes import err

from fb_restore import report
from fb_restore.db import Target
from fb_restore.engine import Failure, Outcome
from fb_restore.errors import Verdict, describe, evidence
from fb_restore.model import Kind, Origin, Phase, Planned, Statement
from fb_restore.preflight import Finding
from fb_restore.script import split


def failure(text: str = "CREATE VIEW V AS SELECT 1 FROM NOPE", *, kind: str = "view",
            name: str = "V", index: int = 0, psql: bool = False,
            exception: BaseException | None = None, attempts: int = 3) -> Failure:
    problem = exception or err("Dynamic SQL Error\n-Table unknown\n-NOPE", sqlstate="42S02")
    stmt = Statement(text, psql, Origin("10_VIEWS/V.sql", 7, index), Kind.SQL)
    planned = Planned(stmt, Phase.VIEW, kind, name)
    return Failure(planned, Verdict.RETRY, describe(problem), evidence(problem), attempts)


def test_findings_go_out_at_their_own_level(capsys):
    report.findings([Finding("info", "target is empty"), Finding("warning", "charset differs"),
                     Finding("error", "not empty")])
    err_text = capsys.readouterr().err
    assert "[INFO] target is empty" in err_text
    assert "[WARNING] charset differs" in err_text
    assert "[ERROR] not empty" in err_text


def test_a_clean_run_says_so_once(capsys):
    out = Outcome(applied=41238, phases_committed=[Phase.TABLE, Phase.GRANT])
    report.summarise(out, 41238)
    text = capsys.readouterr().err
    assert "Done: 41,238/41,238 applied, 0 failed; 2 phase(s) committed" in text
    assert "NOT empty" not in text


def test_a_partial_run_says_what_is_durable(capsys):
    out = Outcome(applied=10, failures=[failure()], phases_committed=[Phase.TABLE],
                  phase_rolled_back=Phase.VIEW)
    report.summarise(out, 12)
    text = capsys.readouterr().err
    assert "Phase 'view' failed and was rolled back" in text
    assert "the target is NOT empty any more" in text
    assert "Drop and recreate it" in text


def test_a_run_that_applied_nothing_does_not_claim_the_target_is_dirty(capsys):
    """A phase commits even when every statement in it failed, so a one-statement
    run reports "1 phase(s) committed" with nothing applied. Sending the operator
    off to drop an untouched database would be a lie — seen for real while proving
    NO WAIT against a second session holding the same CREATE TABLE."""
    report.summarise(Outcome(applied=0, failures=[failure()], phases_committed=[Phase.TABLE]), 1)
    text = capsys.readouterr().err
    assert "NOT empty any more" not in text
    assert "Drop and recreate it" not in text


def test_a_failed_commit_names_the_phase_and_says_what_was_done(capsys):
    """It must not read as "one statement failed": Firebird raised it at commit
    time, on behalf of the whole phase."""
    report.summarise(Outcome(commit_failed=Phase.INDEX, isolated=41,
                             commit_message="key size exceeds implementation restriction for "
                                            "index \"BIG_IDX\"",
                             failures=[failure()], phases_committed=[Phase.INDEX]), 42)
    text = capsys.readouterr().err
    assert "Committing phase 'index' failed" in text
    assert "belongs to the phase, not to one statement" in text
    assert 'key size exceeds implementation restriction for index "BIG_IDX"' in text
    assert "replayed one statement at a time: 41 applied" in text
    assert "rolled back" not in text


def test_retries_cut_short_are_admitted(capsys):
    report.summarise(Outcome(applied=1, failures=[failure()], stopped_early=True,
                             phases_committed=[]), 2)
    assert "might have been resolvable" in capsys.readouterr().err


def test_the_number_applied_after_a_retry_is_named(capsys):
    report.summarise(Outcome(applied=5, deferred_applied=2, phases_committed=[Phase.TABLE]), 5)
    assert "(2 after retry)" in capsys.readouterr().err


# ------------------------------------------------------------------ failure blocks

def test_a_synthesised_header_is_told_apart_from_its_routine(capsys):
    """Both carry the same file and line, so a routine that fails twice — once as
    the header, once as the body — must not read as one file reported twice."""
    body = failure("CREATE OR ALTER PROCEDURE P AS BEGIN X = 1; END", kind="procedure", name="P")
    header = Failure(Planned(body.planned.stmt, Phase.ROUTINE_STUB, "procedure", "P",
                             synthetic=True), body.verdict, body.message, body.evidence, 1)
    report.print_failures(Outcome(failures=[header, body]))
    lines = [line for line in capsys.readouterr().err.splitlines() if "procedure P" in line]
    assert len(lines) == 2 and sum("(header)" in line for line in lines) == 1


def test_a_failure_block_names_the_place_and_quotes_the_engine(capsys):
    report.print_failures(Outcome(failures=[failure()]))
    text = capsys.readouterr().err
    assert "10_VIEWS/V.sql:7  view V" in text
    assert "SQLSTATE 42S02" in text and "tried 3x" in text
    assert "    Dynamic SQL Error" in text and "    -Table unknown" in text


def test_sql_is_never_echoed(capsys):
    """40,000 statements of SQL is the dump again."""
    report.print_failures(Outcome(failures=[failure("CREATE VIEW V AS SELECT SECRET FROM T")]))
    assert "SELECT SECRET" not in capsys.readouterr().err


def test_only_so_many_failures_are_printed(capsys):
    failures = [failure(index=i) for i in range(25)]
    report.print_failures(Outcome(failures=failures), max_errors=3)
    text = capsys.readouterr().err
    assert text.count("view V") == 3
    assert "…and 22 more; --write-failed" in text


def test_nothing_is_printed_when_nothing_failed(capsys):
    report.print_failures(Outcome())
    assert capsys.readouterr().err == ""


def test_the_two_hints_worth_automating(capsys):
    target = Target(dialect=3, charset="UTF8", engine=5.0, page_size=4096)
    report.print_failures(Outcome(failures=[failure(exception=err("key size exceeds",
                                                                 sqlstate="54000"))]), target)
    assert "page size 4096" in capsys.readouterr().err

    report.print_failures(Outcome(failures=[failure(exception=err("Cannot transliterate"))]))
    assert "try --charset" in capsys.readouterr().err


# ------------------------------------------------------------------ --write-failed

def test_the_failed_statements_come_back_as_a_runnable_script(tmp_path, capsys):
    path = tmp_path / "failed.sql"
    failures = [failure(), failure("CREATE OR ALTER PROCEDURE P AS BEGIN END", kind="procedure",
                                   name="P", index=1, psql=True)]
    assert report.write_failed(str(path), failures, source="schema/", database="localhost:t.fdb") == 2

    text = path.read_text()
    assert "-- Source:   schema/" in text and "-- Target:   localhost:t.fdb" in text
    assert "SET TERM ^ ;" in text                       # the PSQL one is wrapped properly
    # …and it parses back into exactly the two statements it names.
    back = [s for s in split(text, "failed.sql").statements if s.kind is Kind.SQL]
    assert [s.text for s in back] == [f.planned.stmt.text for f in failures]


def test_the_file_carries_the_diagnosis_as_comments(tmp_path):
    path = tmp_path / "failed.sql"
    report.write_failed(str(path), [failure()], source="s", database="d")
    text = path.read_text()
    assert "-- 10_VIEWS/V.sql:7  view V  [retry]" in text
    assert "--   Dynamic SQL Error" in text


def test_two_identical_runs_write_identical_files(tmp_path):
    first, second = tmp_path / "a.sql", tmp_path / "b.sql"
    report.write_failed(str(first), [failure()], source="s", database="d")
    report.write_failed(str(second), [failure()], source="s", database="d")
    assert first.read_text() == second.read_text()      # no timestamp anywhere


def test_the_file_is_written_atomically(tmp_path):
    path = tmp_path / "failed.sql"
    path.write_text("previous content")
    report.write_failed(str(path), [failure()], source="s", database="d")
    assert "previous content" not in path.read_text()
    assert list(tmp_path.iterdir()) == [path]           # no staging file left behind


def test_a_dash_writes_to_stdout(capsys):
    report.write_failed("-", [failure()], source="s", database="d")
    assert "CREATE VIEW V AS SELECT 1 FROM NOPE" in capsys.readouterr().out
