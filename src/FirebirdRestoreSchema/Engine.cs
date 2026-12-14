
namespace FirebirdRestoreSchema;

/// <summary>The only thing the engine knows about a database.</summary>
public interface ITx
{
    void Begin();
    void ExecuteImmediate(string sql);
    void Commit();
    void Rollback();
}

/// <summary>One statement that did not apply, and why.</summary>
public sealed record Failure(Planned Planned, Verdict Verdict, string Message, string Evidence, int Attempts)
{
    /// <summary>
    /// Where to look in the input. A synthesised header carries its routine's own origin, so without
    /// saying so the report shows two identical lines for one file — as it did on a real restore.
    /// </summary>
    public string Where
    {
        get
        {
            var what = $"{Planned.Category} {Planned.Name}".Trim();
            if (Planned.Synthetic)
            {
                what += " (header)";
            }
            return $"{Planned.Stmt.Origin}  {what}".TrimEnd();
        }
    }
}

/// <summary>What the run did, in terms a report can print without asking again.</summary>
public sealed class Outcome
{
    public int Applied { get; set; }
    public int DeferredApplied { get; set; }
    public int Isolated { get; set; }                     // applied one at a time after a commit failed
    public List<Failure> Failures { get; } = [];
    public List<Phase?> PhasesCommitted { get; } = [];
    public Phase? PhaseRolledBack { get; set; }
    public Phase? CommitFailed { get; set; }
    public string CommitMessage { get; set; } = "";       // the engine's words about the commit itself
    public string CommitEvidence { get; set; } = "";
    public int Rounds { get; set; }
    public bool StoppedEarly { get; set; }                // a guard cut the retries short
    public Failure? Fatal { get; set; }

    /// <summary>
    /// A commit that failed is not on its own a failure: the phase is replayed one statement at a
    /// time, and if that leaves nothing broken, everything the input asked for is in the database.
    /// </summary>
    public bool Ok => Failures.Count == 0 && PhaseRolledBack is null;
}

/// <summary>
/// Applies planned statements to whatever satisfies <see cref="ITx"/>. Port of the Python
/// predecessor's engine.py.
///
/// The unit of durability is the **phase**. A phase is applied and committed as a whole, so a failure
/// leaves every earlier phase committed — the restore is atomic per phase, not per run, and
/// everything the user reads has to say so.
///
/// There are deliberately **no explicit savepoints**. Firebird already wraps every statement in an
/// implicit statement-level savepoint: a failed DDL statement leaves no partial metadata and does
/// not poison the transaction, so the behaviour an explicit SAVEPOINT would buy is the behaviour
/// already there — at the cost of one extra round trip per statement and an undo log grown by
/// 40,000 named savepoints. (This is where Firebird differs from PostgreSQL, where an error does
/// abort the transaction. The temptation to "add savepoints like everywhere else" is why this
/// paragraph is here. The R0 spike proved it live.)
///
/// Retries happen twice over, and the difference matters: **inside the phase**, while progress is
/// being made (both ordering gaps fb-dump documents are intra-phase), and **after every phase**, for
/// what is genuinely cross-phase and for isc_obj_in_use, which a retry in the *same* transaction can
/// never fix.
///
/// The fixed point always terminates, but its work is quadratic, so two guards stand in front of it:
/// a round limit and a cap on how much may be deferred at all. If a thousand statements fail, the
/// problem is not ordering and retrying them would only hammer the server.
/// </summary>
public sealed class Engine
{
    public const int RetryRounds = 10;  // real ordering gaps resolve in round 1 or 2; ten is generous
    public const int DeferCap = 1000;   // above this the problem is systematic, not ordering

    private readonly ITx _tx;
    private readonly bool _strict;
    private readonly int _retryRounds;
    private readonly int _deferCap;
    private readonly Action<Phase?, int, int, int>? _onPhase;
    private readonly Action<int, int, int>? _onRound;
    private readonly Action<Planned>? _onStatement;
    private readonly Dictionary<int, int> _attempts = [];

    public Engine(ITx tx, bool strict = false, int retryRounds = RetryRounds, int deferCap = DeferCap,
        Action<Phase?, int, int, int>? onPhase = null, Action<int, int, int>? onRound = null,
        Action<Planned>? onStatement = null)
    {
        _tx = tx;
        _strict = strict;
        _retryRounds = Math.Max(1, retryRounds);
        _deferCap = deferCap;
        _onPhase = onPhase;
        _onRound = onRound;
        _onStatement = onStatement;
    }

    public Outcome Apply(IEnumerable<Planned> statements)
    {
        var out_ = new Outcome();
        var deferred = new List<(Planned Item, Failure Fail)>();
        var final = new List<Failure>();   // found by replaying a phase whose commit failed
        foreach (var (phase, group) in Phases(statements))
        {
            _tx.Begin();
            var (done, leftover, fatal) = Sweep(group);
            if (fatal is not null)
            {
                _tx.Rollback();
                out_.PhaseRolledBack = phase;
                out_.Fatal = fatal;
                out_.Failures.AddRange(Collect(deferred));
                out_.Failures.AddRange(Collect(leftover));
                out_.Failures.Add(fatal);
                return Sorted(out_);
            }
            try
            {
                _tx.Commit();
            }
            catch (Exception ex)
            {
                // Firebird finishes some metadata work at commit time: an index whose key turns out
                // to be too long fails here, not where it was created. So the error belongs to the
                // phase, not to whichever statement ran last, and blaming that one would send the
                // reader to an innocent file. Replaying the phase one statement at a time is what
                // finds the real culprit — and it applies everything else on the way.
                out_.CommitFailed = phase;
                out_.CommitMessage = Verdicts.Describe(ex as IEngineError ?? new ErrorShim(ex));
                out_.CommitEvidence = Verdicts.Evidence(ex as IEngineError ?? new ErrorShim(ex));
                Log.Warning($"committing phase '{Name(phase)}' failed; replaying it one "
                            + "statement at a time to find the cause");
                var (applied, broken, isolatedFatal) = Isolate(done);
                out_.Applied += applied;
                out_.Isolated += applied;
                final.AddRange(broken);
                if (isolatedFatal is not null)
                {
                    out_.Fatal = isolatedFatal;
                    out_.Failures.AddRange(Collect(deferred));
                    out_.Failures.AddRange(Collect(leftover));
                    out_.Failures.AddRange(final);
                    out_.Failures.Add(isolatedFatal);
                    return Sorted(out_);
                }
                out_.PhasesCommitted.Add(phase);
                deferred.AddRange(leftover);
                _onPhase?.Invoke(phase, group.Count, applied, leftover.Count + broken.Count);
                continue;
            }
            out_.PhasesCommitted.Add(phase);
            out_.Applied += done.Count;
            deferred.AddRange(leftover);
            _onPhase?.Invoke(phase, group.Count, done.Count, leftover.Count);
        }

        if (deferred.Count > 0 && !_strict)
        {
            var (resolved, remaining, rounds, stoppedEarly) = Drain(deferred);
            out_.Applied += resolved;
            out_.DeferredApplied = resolved;
            out_.Rounds = rounds;
            out_.StoppedEarly = stoppedEarly;
            out_.Failures.AddRange(final);
            out_.Failures.AddRange(remaining);
        }
        else
        {
            out_.Failures.AddRange(final);
            out_.Failures.AddRange(Collect(deferred));
        }
        return Sorted(out_);
    }

    // ------------------------------------------------------------------ after a failed commit

    /// <summary>
    /// Replay a phase with one transaction per statement. A commit that fails takes the whole phase
    /// with it, so this is not a retry of leftovers but a second pass over what had succeeded — the
    /// only way to say *which* statement the server objected to. A statement that reports it already
    /// exists survived the failed commit; that is information, not a problem, and it is reported as
    /// such.
    /// </summary>
    private (int Applied, List<Failure> Broken, Failure? Fatal) Isolate(List<Planned> group)
    {
        QuietRollback();
        var applied = 0;
        var broken = new List<Failure>();
        foreach (var item in group)
        {
            _tx.Begin();
            var fail = Execute(item);
            if (fail is not null)
            {
                QuietRollback();
                if (fail.Verdict == Verdict.Fatal)
                {
                    return (applied, broken, fail);
                }
                broken.Add(fail);
                continue;
            }
            try
            {
                _tx.Commit();
                applied++;
            }
            catch (Exception ex)
            {
                // now it is this statement's own fault
                QuietRollback();
                broken.Add(FailureOf(item, ex, AttemptsOf(item)));
            }
        }
        return (applied, broken, null);
    }

    /// <summary>After a failed commit the transaction is nobody's friend; get rid of it.</summary>
    private void QuietRollback()
    {
        try
        {
            _tx.Rollback();
        }
        catch (Exception ex)
        {
            Log.Debug($"could not roll back after a failed commit: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ inside one phase

    /// <summary>Apply a phase in its own transaction, retrying while it keeps improving.</summary>
    private (List<Planned> Done, List<(Planned, Failure)> Leftover, Failure? Fatal) Sweep(List<Planned> group)
    {
        var pending = group.ToList();
        var done = new List<Planned>();
        var leftover = new List<(Planned, Failure)>();
        var rounds = 0;
        while (true)
        {
            var progressed = new List<Planned>();
            var failed = new List<(Planned, Failure)>();
            foreach (var item in pending)
            {
                var fail = Execute(item);
                if (fail is null)
                {
                    progressed.Add(item);
                    continue;
                }
                if (_strict || fail.Verdict == Verdict.Fatal)
                {
                    return (done, [.. leftover, .. failed], fail);
                }
                // IN_USE cannot improve inside the transaction that met it; neither can EXISTS or a
                // hopeless statement. Only RETRY gets another round here.
                (fail.Verdict == Verdict.Retry ? failed : leftover).Add((item, fail));
            }
            done.AddRange(progressed);
            rounds++;
            if (progressed.Count == 0 || failed.Count == 0 || rounds >= _retryRounds
                || failed.Count > _deferCap)
            {
                return (done, [.. leftover, .. failed], null);
            }
            pending = failed.Select(pair => pair.Item1).ToList();
        }
    }

    // ------------------------------------------------------------------ after every phase

    /// <summary>Retry what is left, one transaction per round, until nothing improves.</summary>
    private (int Resolved, List<Failure> Remaining, int Rounds, bool Stopped) Drain(
        List<(Planned Item, Failure Fail)> deferred)
    {
        var pending = deferred.Where(pair => pair.Fail.Verdict is Verdict.Retry or Verdict.InUse)
            .Select(pair => pair.Item).ToList();
        var frozen = deferred.Where(pair => pair.Fail.Verdict is not (Verdict.Retry or Verdict.InUse))
            .Select(pair => pair.Fail).ToList();
        var last = deferred.ToDictionary(pair => pair.Item.Stmt.Origin.Index, pair => pair.Fail);
        var resolved = 0;
        var rounds = 0;
        var stopped = false;
        while (pending.Count > 0)
        {
            if (rounds >= _retryRounds || pending.Count > _deferCap)
            {
                stopped = true;
                Log.Warning($"{pending.Count} statement(s) still failing after {rounds} round(s); "
                            + "not retrying further");
                break;
            }
            rounds++;
            _tx.Begin();
            var progressed = new List<Planned>();
            var failed = new List<Planned>();
            foreach (var item in pending)
            {
                var fail = Execute(item);
                if (fail is null)
                {
                    progressed.Add(item);
                }
                else if (fail.Verdict == Verdict.Fatal)
                {
                    _tx.Rollback();
                    var remaining = pending.Where(i => !ReferenceEquals(i, item))
                        .Select(i => last[i.Stmt.Origin.Index]).ToList();
                    return (resolved, [.. frozen, fail, .. remaining], rounds, true);
                }
                else
                {
                    failed.Add(item);
                    last[item.Stmt.Origin.Index] = fail;
                }
            }
            _tx.Commit();
            resolved += progressed.Count;
            _onRound?.Invoke(rounds, pending.Count, progressed.Count);
            if (progressed.Count == 0)
            {
                break;
            }
            pending = failed;
        }
        return (resolved, [.. frozen, .. pending.Select(i => last[i.Stmt.Origin.Index])], rounds, stopped);
    }

    // ------------------------------------------------------------------ one statement

    private Failure? Execute(Planned item)
    {
        var index = item.Stmt.Origin.Index;
        _attempts[index] = _attempts.GetValueOrDefault(index) + 1;
        _onStatement?.Invoke(item);
        try
        {
            _tx.ExecuteImmediate(item.Stmt.Text);
        }
        catch (Exception ex)
        {
            return FailureOf(item, ex, _attempts[index]);
        }
        return null;
    }

    private int AttemptsOf(Planned item) => _attempts.GetValueOrDefault(item.Stmt.Origin.Index);

    private static Failure FailureOf(Planned item, Exception ex, int attempts)
    {
        var error = ex as IEngineError ?? new ErrorShim(ex);
        return new Failure(item, Verdicts.Classify(error), Verdicts.Describe(error),
            Verdicts.Evidence(error), attempts);
    }

    private static string Name(Phase? phase) => phase is null ? "unclassified" : Model.PhaseName(phase);

    /// <summary>
    /// Executable statements grouped by phase, in the plan's own order. Client-side directives and
    /// comments never reach the server: SET SQL DIALECT is an isql command the engine rejects, and a
    /// comment is not a statement.
    /// </summary>
    private static List<(Phase? Phase, List<Planned> Group)> Phases(IEnumerable<Planned> statements)
    {
        var groups = new List<(Phase?, List<Planned>)>();
        foreach (var item in statements.Where(p => p.Executable))
        {
            var key = item.SortKey;
            if (groups.Count > 0 && groups[^1].Item1 is not null && (int)groups[^1].Item1! == key)
            {
                groups[^1].Item2.Add(item);
            }
            else if (groups.Count > 0 && groups[^1].Item1 is null && key == Model.Last)
            {
                groups[^1].Item2.Add(item);
            }
            else
            {
                groups.Add((key == Model.Last ? null : (Phase)key, [item]));
            }
        }
        return groups;
    }

    private static List<Failure> Collect(List<(Planned Item, Failure Fail)> pairs) =>
        [.. pairs.Select(pair => pair.Fail)];

    /// <summary>Failures in the order they were written, not the order they were tried.</summary>
    private static Outcome Sorted(Outcome out_)
    {
        out_.Failures.Sort((a, b) => a.Planned.Stmt.Origin.Index.CompareTo(b.Planned.Stmt.Origin.Index));
        return out_;
    }

    /// <summary>
    /// The bridge from a provider exception to the classifier for the exceptions that carry no
    /// numbers of their own (a commit's transport failure, for one). Everything the provider raises
    /// arrives as IEngineError from R3's adapter; this shim reports the message and lets the
    /// inverted classification do the rest.
    /// </summary>
    private sealed class ErrorShim(Exception ex) : IEngineError
    {
        public string Message { get; } = ex.Message;
        public string? SqlState => null;
        public int? SqlCode => null;
        public IReadOnlyCollection<int> GdsCodes { get; } = [];
        public bool DriverInterfaceError => false;
    }
}
