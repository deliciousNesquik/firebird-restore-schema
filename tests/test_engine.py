"""The apply engine: phases, durability, retries and the guards on them."""

from __future__ import annotations

import pytest
from fakes import FakeTx, err

from fb_restore import isc
from fb_restore.engine import DEFER_CAP, Engine, Outcome
from fb_restore.errors import Verdict
from fb_restore.model import Kind, Origin, Phase, Planned, Statement


def item(text: str, phase: Phase | None, index: int = 0, *, executable: bool = True,
         kind: str = "table", name: str = "T") -> Planned:
    stmt = Statement(text, False, Origin("t.sql", index + 1, index), Kind.SQL)
    return Planned(stmt, phase, kind, name, executable=executable)


def plan(*pairs: tuple[str, Phase | None]) -> list[Planned]:
    return [item(text, phase, index) for index, (text, phase) in enumerate(pairs)]


def run(statements, tx: FakeTx, **kw) -> Outcome:
    return Engine(tx, **kw).apply(statements)


# ------------------------------------------------------------------ phases and transactions

def test_one_transaction_per_phase():
    tx = FakeTx()
    out = run(plan(("TABLE", Phase.TABLE), ("KEY", Phase.KEY), ("GRANT", Phase.GRANT)), tx)
    assert tx.log == ["BEGIN", "TABLE", "COMMIT", "BEGIN", "KEY", "COMMIT",
                      "BEGIN", "GRANT", "COMMIT"]
    assert out.ok and out.applied == 3
    assert out.phases_committed == [Phase.TABLE, Phase.KEY, Phase.GRANT]


def test_the_engine_applies_the_plan_as_given_and_never_reorders_it():
    """Ordering is the planner's single responsibility. If the engine sorted too,
    a planner bug would be invisible here and visible only on a live database."""
    tx = FakeTx()
    run(plan(("GRANT", Phase.GRANT), ("TABLE", Phase.TABLE)), tx)
    assert tx.committed == ["GRANT", "TABLE"]


def test_statements_of_one_phase_share_its_transaction():
    tx = FakeTx()
    run(plan(("A", Phase.TABLE), ("B", Phase.TABLE)), tx)
    assert tx.log == ["BEGIN", "A", "B", "COMMIT"]


def test_an_empty_plan_opens_no_transaction():
    tx = FakeTx()
    assert run([], tx).ok and tx.log == []


def test_client_side_directives_never_reach_the_server():
    """SET SQL DIALECT is an isql command: the server rejects it, so it must not be sent."""
    tx = FakeTx()
    out = run([item("SET SQL DIALECT 3", Phase.DIALECT, 0, executable=False),
               item("CREATE TABLE T (A INT)", Phase.TABLE, 1)], tx)
    assert tx.committed == ["CREATE TABLE T (A INT)"] and out.applied == 1


def test_statements_with_no_phase_form_a_phase_of_their_own():
    tx = FakeTx()
    run(plan(("TABLE", Phase.TABLE), ("INSERT", None)), tx)
    assert tx.log == ["BEGIN", "TABLE", "COMMIT", "BEGIN", "INSERT", "COMMIT"]


def test_the_phase_hook_reports_what_happened():
    seen = []
    tx = FakeTx(fail={"BAD": err("nope")})
    run(plan(("GOOD", Phase.TABLE), ("BAD", Phase.TABLE)), tx,
        on_phase=lambda phase, total, done, deferred: seen.append((phase, total, done, deferred)))
    assert seen == [(Phase.TABLE, 2, 1, 1)]


# ------------------------------------------------------------------ durability

def test_a_fatal_failure_rolls_back_only_its_own_phase():
    tx = FakeTx(fail={"KEY": err("gone", gds=(isc.CODES["isc_network_error"],))})
    out = run(plan(("TABLE", Phase.TABLE), ("KEY", Phase.KEY), ("GRANT", Phase.GRANT)), tx)
    assert tx.log[-1] == "ROLLBACK"
    assert tx.committed == ["TABLE"]                 # the phase before it survives
    assert out.phase_rolled_back is Phase.KEY and not out.ok
    assert [f.verdict for f in out.failures] == [Verdict.FATAL]
    assert "GRANT" not in tx.log                     # nothing after the failure was tried


def test_the_target_is_not_empty_any_more_after_a_partial_run():
    """The property every message has to carry: fb-restore is atomic per phase,
    not per run."""
    tx = FakeTx(fail={"VIEW": err("gone", gds=(isc.CODES["isc_shutdown"],))})
    out = run(plan(("TABLE", Phase.TABLE), ("VIEW", Phase.VIEW)), tx)
    assert out.phases_committed == [Phase.TABLE] and tx.committed == ["TABLE"]


def test_a_failed_commit_says_the_state_is_unknown():
    tx = FakeTx(fail_commit="TABLE")
    out = run(plan(("TABLE", Phase.TABLE)), tx)
    assert out.commit_failed is Phase.TABLE
    assert out.phase_rolled_back is None             # neither committed nor rolled back
    assert not out.ok and out.failures


def test_a_transaction_that_cannot_be_started_is_not_swallowed():
    with pytest.raises(Exception, match="cannot start a transaction"):
        run(plan(("TABLE", Phase.TABLE)), FakeTx(fail_begin=True))


# ------------------------------------------------------------------ retries inside a phase

def _once(exception):
    """Fail the first attempt, succeed afterwards."""
    return lambda attempt: exception if attempt == 1 else None


def test_a_computed_column_that_needs_a_later_table_resolves_in_its_own_phase():
    tx = FakeTx(fail={"COMPUTED": _once(err("Table unknown", sqlstate="42S02"))})
    out = run(plan(("CREATE TABLE A (X COMPUTED BY (SELECT 1 FROM B))", Phase.TABLE),
                   ("CREATE TABLE B (ID INT)", Phase.TABLE)), tx)
    assert out.ok and out.applied == 2
    assert tx.log.count("BEGIN") == 1                # one phase, one transaction
    assert tx.attempts["CREATE TABLE A (X COMPUTED BY (SELECT 1 FROM B))"] == 2


def test_a_view_over_a_view_resolves_in_its_own_phase():
    tx = FakeTx(fail={"V_OUTER": _once(err("Table unknown", sqlstate="42S02"))})
    out = run(plan(("CREATE VIEW V_OUTER AS SELECT * FROM V_INNER", Phase.VIEW),
                   ("CREATE VIEW V_INNER AS SELECT 1 FROM T", Phase.VIEW)), tx)
    assert out.ok and tx.committed[-1].startswith("CREATE VIEW V_OUTER")


def test_a_statement_that_always_fails_is_tried_a_bounded_number_of_times():
    """The anti-infinite-loop test. Three attempts, and not one more: the first
    pass, one unproductive round that ends the phase's fixed point, and a single
    chance in the drain once the later phases have committed."""
    tx = FakeTx(fail={"BAD": err("nope", sqlstate="42S02")})
    out = run(plan(("GOOD", Phase.TABLE), ("BAD", Phase.TABLE)), tx)
    assert tx.attempts["BAD"] == 3
    assert out.applied == 1 and len(out.failures) == 1
    assert tx.committed == ["GOOD"]                  # the phase still commits what worked


def test_an_object_in_use_is_not_retried_inside_the_transaction_that_met_it():
    tx = FakeTx(fail={"BUSY": _once(err("in use", gds=(isc.CODES["isc_obj_in_use"],)))})
    out = run(plan(("BUSY", Phase.TABLE), ("GOOD", Phase.TABLE)), tx)
    # One attempt in the phase, then the drain in a transaction of its own.
    assert tx.attempts["BUSY"] == 2 and tx.log.count("BEGIN") == 2
    assert out.ok and out.deferred_applied == 1


@pytest.mark.parametrize("problem, verdict", [
    (err("already exists", sqlstate="42S01"), Verdict.EXISTS),
    (err("key size too big", sqlstate="54000"), Verdict.HOPELESS),
])
def test_what_cannot_improve_is_never_retried(problem, verdict):
    tx = FakeTx(fail={"BAD": problem})
    out = run(plan(("BAD", Phase.TABLE)), tx)
    assert tx.attempts["BAD"] == 1
    assert [f.verdict for f in out.failures] == [verdict]


# ------------------------------------------------------------------ the drain after all phases

def test_a_cross_phase_dependency_resolves_after_the_phases():
    tx = FakeTx(fail={"INDEX": _once(err("Function unknown", sqlstate="42S02"))})
    out = run(plan(("CREATE INDEX I ON T COMPUTED BY (F(A))", Phase.INDEX),
                   ("CREATE OR ALTER FUNCTION F RETURNS INT AS BEGIN END", Phase.ROUTINE)), tx)
    assert out.ok and out.deferred_applied == 1 and out.rounds == 1


def test_each_drain_round_is_its_own_transaction_and_keeps_its_successes():
    tx = FakeTx(fail={"A": _once(err("later", sqlstate="42S02")),
                      "B": err("never", sqlstate="42S02")})
    out = run(plan(("A", Phase.TABLE), ("B", Phase.TABLE)), tx)
    assert "A" in tx.committed and "B" not in tx.committed
    assert len(out.failures) == 1 and out.failures[0].planned.stmt.text == "B"


def test_the_round_limit_stops_the_retries_and_says_so(capsys):
    """Four statements that each need one more round than the last: with three
    rounds allowed, three of them make it and the fourth is reported."""
    busy = (isc.CODES["isc_obj_in_use"],)      # never retried inside its own phase
    def after(n):
        return lambda attempt: None if attempt >= n else err("in use", gds=busy)

    tx = FakeTx(fail={"A": after(2), "B": after(3), "C": after(4), "D": after(5)})
    out = run(plan(("A", Phase.TABLE), ("B", Phase.TABLE), ("C", Phase.TABLE),
                   ("D", Phase.TABLE)), tx, retry_rounds=3)
    assert out.rounds == 3 and out.stopped_early
    assert out.deferred_applied == 3 and [f.planned.stmt.text for f in out.failures] == ["D"]
    assert "not retrying further" in capsys.readouterr().err


def test_the_defer_cap_refuses_to_hammer_the_server(capsys):
    """Above the cap the problem is systematic, not ordering: a report beats
    another ten thousand attempts."""
    statements = plan(*[(f"BAD{i}", Phase.TABLE) for i in range(DEFER_CAP + 1)])
    tx = FakeTx(fail={"BAD": err("nope", sqlstate="42S02")})
    out = run(statements, tx, defer_cap=5)
    assert len(out.failures) == DEFER_CAP + 1
    assert all(count == 1 for count in tx.attempts.values())     # never retried at all
    assert "not retrying further" in capsys.readouterr().err


def test_a_fatal_failure_inside_a_phase_stops_everything():
    tx = FakeTx(fail={"A": err("later", sqlstate="42S02"),
                      "B": err("gone", gds=(isc.CODES["isc_shutdown"],))})
    out = run(plan(("A", Phase.TABLE), ("B", Phase.TABLE)), tx)
    assert tx.log[-1] == "ROLLBACK"
    assert {f.verdict for f in out.failures} == {Verdict.RETRY, Verdict.FATAL}


def test_a_connection_lost_during_the_drain_stops_everything():
    """The server can go away between phases; what was deferred is then reported
    as it last failed, not silently dropped."""
    def dies(attempt):
        return (err("later", sqlstate="42S02") if attempt < 3
                else err("gone", gds=(isc.CODES["isc_network_error"],)))

    tx = FakeTx(fail={"A": dies, "B": _once(err("later", sqlstate="42S02"))})
    out = run(plan(("A", Phase.TABLE), ("B", Phase.TABLE)), tx)
    assert tx.log[-1] == "ROLLBACK"
    assert tx.committed == ["B"]                     # the round that worked stays committed
    assert [(f.planned.stmt.text, f.verdict) for f in out.failures] == [("A", Verdict.FATAL)]


def test_the_round_hook_reports_progress():
    seen = []
    tx = FakeTx(fail={"A": _once(err("later", sqlstate="42S02"))})
    run(plan(("A", Phase.TABLE),), tx, on_round=lambda r, pending, applied:
        seen.append((r, pending, applied)))
    assert seen == [(1, 1, 1)]


# ------------------------------------------------------------------ strict

def test_strict_stops_at_the_first_failure_whatever_its_verdict():
    tx = FakeTx(fail={"BAD": err("later", sqlstate="42S02")})
    out = run(plan(("BAD", Phase.TABLE), ("GOOD", Phase.TABLE)), tx, strict=True)
    assert tx.log == ["BEGIN", "BAD", "ROLLBACK"]
    assert len(out.failures) == 1 and out.phase_rolled_back is Phase.TABLE
    assert tx.committed == []


def test_strict_would_reject_a_valid_dump_with_a_forward_reference():
    """The documented trade-off: --strict is a gate, not the way to restore."""
    tx = FakeTx(fail={"COMPUTED": _once(err("Table unknown", sqlstate="42S02"))})
    lenient = plan(("CREATE TABLE A (X COMPUTED BY (SELECT 1 FROM B))", Phase.TABLE),
                   ("CREATE TABLE B (ID INT)", Phase.TABLE))
    assert run(lenient, tx).ok
    assert not run(lenient, FakeTx(fail={"COMPUTED": _once(err("Table unknown",
                                                               sqlstate="42S02"))}),
                   strict=True).ok


# ------------------------------------------------------------------ reporting

def test_failures_are_reported_in_the_order_they_were_written():
    tx = FakeTx(fail={"BAD": err("nope", sqlstate="42S01")})
    out = run([item("BAD-second", Phase.GRANT, 5), item("BAD-first", Phase.TABLE, 2)], tx)
    assert [f.planned.stmt.origin.index for f in out.failures] == [2, 5]


def test_a_failure_carries_where_and_why():
    tx = FakeTx(fail={"BAD": err("Table unknown\n-BOOM", sqlstate="42S02", sqlcode=-204,
                                 gds=(isc.CODES["isc_dsql_error"],))})
    out = run([item("BAD", Phase.TABLE, 3, kind="view", name="V_X")], tx)
    failure = out.failures[0]
    assert failure.where == "t.sql:4  view V_X"
    assert failure.message == "Table unknown\n-BOOM"
    assert "SQLSTATE 42S02" in failure.evidence and "isc_dsql_error" in failure.evidence
    assert failure.attempts == 2


def test_the_statement_hook_sees_every_attempt():
    seen = []
    tx = FakeTx()
    run(plan(("A", Phase.TABLE), ("B", Phase.GRANT)), tx, on_statement=lambda p: seen.append(p.name))
    assert len(seen) == 2


# ------------------------------------------------------------------ a commit that fails

def test_a_failed_commit_is_replayed_one_statement_at_a_time():
    """Firebird finishes some metadata work at commit time — an index whose key is
    too long fails there, not where it was created. Blaming the statement that ran
    last would send the reader to an innocent file; replaying the phase finds the
    real one and applies everything else."""
    # BAD executes without complaint and brings the commit down — which is exactly
    # why the phase, not the last statement, is what failed.
    tx = FakeTx(fail_commit="BAD")
    out = run(plan(("GOOD-1", Phase.INDEX), ("BAD", Phase.INDEX), ("GOOD-2", Phase.INDEX)), tx)
    assert out.commit_failed is Phase.INDEX and "commit failed" in out.commit_message
    assert out.isolated == 2 and tx.committed == ["GOOD-1", "GOOD-2"]
    assert [f.planned.stmt.text for f in out.failures] == ["BAD"]      # named, and only it


def test_the_run_continues_after_a_failed_commit():
    """One bad index used to cost every phase after it — 24,000 statements never
    attempted. It must not."""
    tx = FakeTx(fail_commit="INDEX")
    out = run(plan(("INDEX", Phase.INDEX), ("VIEW", Phase.VIEW), ("GRANT", Phase.GRANT)), tx)
    assert tx.committed == ["VIEW", "GRANT"]                 # the phases after it still ran
    assert out.commit_failed is Phase.INDEX
    assert [f.planned.stmt.text for f in out.failures] == ["INDEX"]
    assert out.phases_committed == [Phase.INDEX, Phase.VIEW, Phase.GRANT]


def test_a_statement_that_survived_the_failed_commit_is_not_a_problem():
    """If the server did keep some of the phase, the replay meets "already exists";
    that is information, not damage."""
    tx = FakeTx(fail={"KEPT": lambda attempt: None if attempt == 1
                      else err("already exists", sqlstate="42S01")},
                fail_commit="KEPT")
    out = run(plan(("KEPT", Phase.TABLE),), tx)
    assert [f.verdict for f in out.failures] == [Verdict.EXISTS]


def test_a_fatal_error_during_the_replay_stops_the_run():
    tx = FakeTx(fail={"GONE": lambda attempt: None if attempt == 1
                      else err("gone", gds=(isc.CODES["isc_network_error"],))},
                fail_commit="GONE")
    out = run(plan(("GONE", Phase.TABLE), ("LATER", Phase.VIEW)), tx)
    assert out.fatal is not None and "LATER" not in tx.log
