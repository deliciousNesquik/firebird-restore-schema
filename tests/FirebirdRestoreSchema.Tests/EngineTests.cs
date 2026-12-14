using FirebirdRestoreSchema;

namespace FirebirdRestoreSchema.Tests;

/// <summary>
/// The transaction fake: Committed and Pending are kept separately — the only way to prove offline
/// what a rollback leaves behind. OnExecute injects statement failures; OnCommit injects commit
/// failures (the R0 spike's shapes).
/// </summary>
public sealed class FakeTx : ITx
{
    public List<string> Committed { get; } = [];
    public List<string> Pending { get; } = [];
    public List<string> Sent { get; } = [];
    public int Begins { get; private set; }
    public int Commits { get; private set; }
    public int Rollbacks { get; private set; }
    private readonly Dictionary<string, int> _execCount = [];
    public Func<string, Exception?>? OnExecute { get; set; }
    public Func<Exception?>? OnCommit { get; set; }

    public void Begin()
    {
        Begins++;
        Pending.Clear();
    }

    public void ExecuteImmediate(string sql)
    {
        Sent.Add(sql);
        _execCount[sql] = _execCount.GetValueOrDefault(sql) + 1;
        var ex = OnExecute?.Invoke(sql);
        if (ex is not null)
        {
            throw ex;
        }
        Pending.Add(sql);
    }

    public void Commit()
    {
        Commits++;
        var ex = OnCommit?.Invoke();
        if (ex is not null)
        {
            throw ex;
        }
        Committed.AddRange(Pending);
        Pending.Clear();
    }

    public void Rollback()
    {
        Rollbacks++;
        Pending.Clear();
    }

    /// <summary>How many times a statement has been executed so far (1 on its first attempt).</summary>
    public int Executions(string sql) => _execCount.GetValueOrDefault(sql);
}

public class EngineTests
{
    private readonly LogScope _scope = new();

    private static Planned P(string sql, Phase phase, int index = 0, bool synthetic = false) =>
        new(new Statement(sql, false, new Origin("f.sql", 1 + index, index)), phase, "table", "OBJ",
            Synthetic: synthetic);

    private static FakeError Err(string message, string state = "42000") => new(message, state);

    private static FakeError InUse() => new("lock conflict on no wait transaction",
        gds: [Isc.Codes["isc_obj_in_use"]]);

    private static FakeError Deadlock() => new("deadlock\nupdate conflicts with concurrent update",
        "40001", gds: [Isc.Codes["isc_deadlock"]]);

    [Fact]
    public void Only_executable_statements_reach_the_server_one_transaction_per_phase()
    {
        var tx = new FakeTx();
        var engine = new Engine(tx);
        var statements = new List<Planned>
        {
            P("CREATE TABLE A (ID INT)", Phase.Table, 0),
            new(new Statement("-- note", false, new Origin("f.sql", 2, 1), Kind.Comment), null, "", "",
                Executable: false),
            new(new Statement("SET SQL DIALECT 3", false, new Origin("f.sql", 3, 2), Kind.Directive), Phase.Dialect,
                "dialect", "3", Executable: false),
            P("GRANT SELECT ON A TO U", Phase.Grant, 3),
        };

        var outcome = engine.Apply(statements);

        Assert.Equal(2, tx.Begins);
        Assert.Equal(2, tx.Commits);
        Assert.Equal(["CREATE TABLE A (ID INT)", "GRANT SELECT ON A TO U"], tx.Committed);
        Assert.Equal([Phase.Table, Phase.Grant], outcome.PhasesCommitted);
        Assert.Equal(2, outcome.Applied);
        Assert.True(outcome.Ok);
    }

    [Fact]
    public void The_engine_never_sorts_the_plan_already_did()
    {
        var tx = new FakeTx();
        var engine = new Engine(tx);
        // deliberately out of phase order: the engine must execute it exactly as given
        var statements = new List<Planned>
        {
            P("GRANT SELECT ON A TO U", Phase.Grant, 0),
            P("CREATE TABLE A (ID INT)", Phase.Table, 1),
        };

        engine.Apply(statements);

        Assert.Equal(["GRANT SELECT ON A TO U", "CREATE TABLE A (ID INT)"], tx.Sent);
    }

    [Fact]
    public void An_ordering_gap_resolves_inside_its_phase()
    {
        var tx = new FakeTx();
        tx.OnExecute = sql => sql == "CREATE TABLE B"
            ? (tx.Executions(sql) == 1 ? Err("object unknown on first pass") : null)
            : null;
        var engine = new Engine(tx);
        var statements = new List<Planned>
        {
            P("CREATE TABLE A", Phase.Table, 0),
            P("CREATE TABLE B", Phase.Table, 1),
        };

        var outcome = engine.Apply(statements);

        Assert.True(outcome.Ok);
        Assert.Equal(2, outcome.Applied);
        Assert.Equal(0, outcome.DeferredApplied); // resolved in its own phase, not in the drain
        Assert.Contains("CREATE TABLE B", tx.Committed);
    }

    [Fact]
    public void In_use_defers_to_the_drain_which_runs_after_every_phase()
    {
        var tx = new FakeTx();
        tx.OnExecute = sql => sql == "CREATE VIEW V" && tx.Executions(sql) == 1 ? InUse() : null;
        var engine = new Engine(tx);
        var statements = new List<Planned>
        {
            P("CREATE TABLE A", Phase.Table, 0),
            P("CREATE VIEW V", Phase.View, 1),
            P("GRANT SELECT ON A TO U", Phase.Grant, 2),
        };

        var outcome = engine.Apply(statements);

        Assert.True(outcome.Ok);
        Assert.Equal(3, outcome.Applied);
        Assert.Equal(1, outcome.DeferredApplied);
        Assert.Equal(1, outcome.Rounds);
        // the drain commits after every real phase: the view lands last
        Assert.Equal(["CREATE TABLE A", "GRANT SELECT ON A TO U", "CREATE VIEW V"], tx.Committed);
    }

    [Fact]
    public void A_fatal_rolls_back_exactly_its_phase()
    {
        var tx = new FakeTx();
        tx.OnExecute = sql => sql == "CREATE TABLE B" ? Deadlock() : null;
        var engine = new Engine(tx);
        var statements = new List<Planned>
        {
            P("CREATE TABLE A", Phase.Table, 0),
            P("CREATE TABLE B", Phase.Table, 1),
            P("CREATE DOMAIN D INT", Phase.Domain, 2),
        };

        var outcome = engine.Apply(statements);

        Assert.False(outcome.Ok);
        Assert.Equal(Phase.Table, outcome.PhaseRolledBack);
        Assert.NotNull(outcome.Fatal);
        Assert.Equal(Verdict.Fatal, outcome.Fatal.Verdict);
        // A's phase was rolled back: nothing committed, nothing pending, D never begun
        Assert.Empty(tx.Committed);
        Assert.Empty(tx.Pending);
        Assert.Equal(1, tx.Rollbacks);
        Assert.Equal(0, outcome.Applied);
        Assert.Single(outcome.Failures);
        Assert.Equal(1, outcome.Failures[0].Planned.Stmt.Origin.Index);
    }

    [Fact]
    public void A_failed_commit_is_replayed_one_statement_at_a_time_and_attributed()
    {
        var tx = new FakeTx();
        var commitThrew = false;
        tx.OnExecute = sql => commitThrew && sql == "CREATE TABLE B"
            ? new FakeError("key size exceeds implementation restriction", "42000",
                gds: [Isc.Codes["isc_no_dup"]])
            : null;
        tx.OnCommit = () =>
        {
            if (!commitThrew)
            {
                commitThrew = true;
                return Err("key size exceeds implementation restriction", "42000");
            }
            return null;
        };
        var engine = new Engine(tx);
        var statements = new List<Planned>
        {
            P("CREATE TABLE A", Phase.Table, 0),
            P("CREATE TABLE B", Phase.Table, 1),
            P("CREATE TABLE C", Phase.Table, 2),
        };

        var outcome = engine.Apply(statements);

        Assert.Equal(Phase.Table, outcome.CommitFailed);
        Assert.Equal(2, outcome.Isolated); // A and C applied one at a time after the failed commit
        Assert.Equal(2, outcome.Applied);
        Assert.Single(outcome.Failures);
        Assert.Equal("CREATE TABLE B", outcome.Failures[0].Planned.Stmt.Text);
        Assert.Equal(Verdict.Hopeless, outcome.Failures[0].Verdict); // isc_no_dup
        Assert.Equal(1, outcome.Failures[0].Planned.Stmt.Origin.Index); // the guilty one, by index
        Assert.Contains(Phase.Table, outcome.PhasesCommitted); // the phase still landed
        Assert.Equal(["CREATE TABLE A", "CREATE TABLE C"], tx.Committed);
    }

    [Fact]
    public void An_exists_verdict_freezes_without_drain_retries()
    {
        var tx = new FakeTx();
        tx.OnExecute = sql => sql == "CREATE TABLE A"
            ? new FakeError("already exists", "42S01")
            : null;
        var engine = new Engine(tx);
        var statements = new List<Planned> { P("CREATE TABLE A", Phase.Table, 0) };

        var outcome = engine.Apply(statements);

        Assert.Single(outcome.Failures);
        Assert.Equal(Verdict.Exists, outcome.Failures[0].Verdict);
        Assert.Equal(1, outcome.Failures[0].Attempts); // frozen: the drain never retried it
        Assert.False(outcome.Ok);
    }

    [Fact]
    public void The_drain_stops_at_its_round_limit_and_says_so()
    {
        // Z resolves in drain round 1 and X in round 2 — progress every round keeps the loop going —
        // while Y never resolves, and once the rounds run out the guard cuts it short and says so.
        var tx = new FakeTx();
        tx.OnExecute = sql =>
        {
            var n = sql switch
            {
                "CREATE TABLE X" => 2, // fails on its first two executions
                "CREATE TABLE Z" => 1, // fails only in the sweep
                _ => int.MaxValue,     // Y never resolves
            };
            return sql is "CREATE TABLE X" or "CREATE TABLE Y" or "CREATE TABLE Z"
                && tx.Executions(sql) <= n ? InUse() : null;
        };
        var stderr = new StringWriter();
        Log.SetWriter(stderr);
        var engine = new Engine(tx, retryRounds: 2);
        var statements = new List<Planned>
        {
            P("CREATE TABLE X", Phase.Table, 0),
            P("CREATE TABLE Y", Phase.Table, 1),
            P("CREATE TABLE Z", Phase.Table, 2),
        };

        var outcome = engine.Apply(statements);

        Assert.True(outcome.StoppedEarly);
        Assert.Equal(2, outcome.Rounds);
        Assert.Equal(2, outcome.DeferredApplied); // X and Z resolved in the drain
        Assert.Single(outcome.Failures);          // Y did not
        Assert.Contains("1 statement(s) still failing after 2 round(s)", stderr.ToString());
    }

    [Fact]
    public void The_defer_cap_stops_a_systematic_failure_early()
    {
        var tx = new FakeTx();
        tx.OnExecute = sql => sql.StartsWith("CREATE TABLE") ? InUse() : null;
        var stderr = new StringWriter();
        Log.SetWriter(stderr);
        var engine = new Engine(tx, deferCap: 2);
        var statements = new List<Planned>
        {
            P("CREATE TABLE A", Phase.Table, 0),
            P("CREATE TABLE B", Phase.Table, 1),
            P("CREATE TABLE C", Phase.Table, 2),
        };

        var outcome = engine.Apply(statements);

        Assert.True(outcome.StoppedEarly);
        Assert.Equal(3, outcome.Failures.Count);
        Assert.Contains("3 statement(s) still failing after 0 round(s)", stderr.ToString());
    }

    [Fact]
    public void Strict_mode_stops_at_the_first_failure()
    {
        var tx = new FakeTx();
        tx.OnExecute = sql => sql == "CREATE TABLE B" ? Err("object unknown") : null;
        var engine = new Engine(tx, strict: true);
        var statements = new List<Planned>
        {
            P("CREATE TABLE A", Phase.Table, 0),
            P("CREATE TABLE B", Phase.Table, 1),
        };

        var outcome = engine.Apply(statements);

        Assert.False(outcome.Ok);
        Assert.Equal(Phase.Table, outcome.PhaseRolledBack);
        Assert.NotNull(outcome.Fatal);
        Assert.Equal("CREATE TABLE B", outcome.Fatal.Planned.Stmt.Text);
        Assert.Empty(tx.Committed);
    }

    [Fact]
    public void Failures_report_in_input_order_not_trial_order()
    {
        var tx = new FakeTx();
        tx.OnExecute = sql => sql == "CREATE TABLE A" ? InUse() : sql == "CREATE TABLE C" ? Deadlock() : null;
        var engine = new Engine(tx);
        var statements = new List<Planned>
        {
            P("CREATE TABLE A", Phase.Table, 0),
            P("CREATE TABLE B", Phase.Table, 1),
            P("CREATE TABLE C", Phase.Table, 2),
        };

        var outcome = engine.Apply(statements);

        Assert.Equal([0, 2], outcome.Failures.Select(f => f.Planned.Stmt.Origin.Index));
    }

    [Fact]
    public void Where_marks_a_synthesized_header()
    {
        var tx = new FakeTx();
        tx.OnExecute = sql => sql.Contains("P") ? Err("body separator was never found", "42000") : null;
        var engine = new Engine(tx);
        var header = new Statement("CREATE OR ALTER PROCEDURE P\nAS\nBEGIN END", true,
            new Origin("12_PROCEDURES/P.sql", 3, 0));
        var planned = new Planned(header, Phase.RoutineStub, "procedure", "P", Synthetic: true);

        var outcome = engine.Apply([planned]);

        Assert.Single(outcome.Failures);
        Assert.Contains("(header)", outcome.Failures[0].Where);
        Assert.Contains("12_PROCEDURES/P.sql:3", outcome.Failures[0].Where);
    }

    [Fact]
    public void Attempts_are_counted_per_statement()
    {
        // IN_USE defers immediately (no in-phase retry), so B's second execution is the drain's.
        var tx = new FakeTx();
        tx.OnExecute = sql => sql == "CREATE TABLE B" && tx.Executions(sql) == 1 ? InUse() : null;
        var engine = new Engine(tx, retryRounds: 5);
        var statements = new List<Planned>
        {
            P("CREATE TABLE A", Phase.Table, 0),
            P("CREATE TABLE B", Phase.Table, 1),
        };

        var outcome = engine.Apply(statements);

        Assert.True(outcome.Ok);
        Assert.Equal(1, outcome.DeferredApplied);
        Assert.Equal(2, tx.Executions("CREATE TABLE B")); // sweep + drain, then it succeeded
    }
}
