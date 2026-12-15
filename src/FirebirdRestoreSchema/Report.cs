using System.Text;

namespace FirebirdRestoreSchema;

/// <summary>
/// What the user reads while it runs, and afterwards. Port of the Python predecessor's report.py
/// (the preflight findings and the target-aware hint arrive with Phase R3).
///
/// Two rules shape all of it. **Never echo SQL**: forty thousand statements of it is the dump again,
/// so a failure shows the first line and nothing more. And **no wall-clock anywhere**, not even in
/// the summary — timestamps are the caller's job, and the same reasoning applies to elapsed time
/// (time fb-restore …). The payoff is that two identical runs produce identical stderr, which a
/// test can assert.
///
/// The summary always ends by saying what is durable. The restore is atomic per phase, not per run,
/// and the one place it would be comfortable to soften that is exactly the place it must not be.
/// </summary>
public static class Report
{
    /// <summary>The preflight findings, one line each at their level.</summary>
    public static void Findings(IEnumerable<Finding> findings)
    {
        foreach (var item in findings)
        {
            if (item.Level == Finding.Error)
            {
                Log.Error(item.Text);
            }
            else if (item.Level == Finding.Warning)
            {
                Log.Warning(item.Text);
            }
            else
            {
                Log.Info(item.Text);
            }
        }
    }

    /// <summary>One line per drain round: a heartbeat inside the long ones.</summary>
    public static void Rounds(int number, int pending, int applied) =>
        Log.Info($"Retry round {number}: {pending} pending, {applied} applied");

    /// <summary>The last word: what was applied, what was not, and what is durable now.</summary>
    public static void Summarise(Outcome outcome, int total)
    {
        var after = outcome.DeferredApplied > 0 ? $" ({outcome.DeferredApplied} after retry)" : "";
        var line = $"Done: {outcome.Applied}/{total} applied{after}, "
                   + $"{outcome.Failures.Count} failed; {outcome.PhasesCommitted.Count} phase(s) committed";
        if (outcome.Ok)
        {
            Log.Info(line);
        }
        else
        {
            Log.Error(line);
        }

        if (outcome.CommitFailed is { } commitFailed)
        {
            Log.Warning("Committing phase '" + Model.PhaseName(commitFailed) + "' failed — Firebird finishes "
                        + "some metadata work at commit time, so the error belongs to the phase, not to one statement:");
            foreach (var line2 in outcome.CommitMessage.Split('\n'))
            {
                Log.Warning($"    {line2}");
            }
            Log.Warning($"    the phase was replayed one statement at a time: {outcome.Isolated} applied");
        }
        if (outcome.PhaseRolledBack is { } rolledBack)
        {
            Log.Error($"Phase '{Model.PhaseName(rolledBack)}' failed and was rolled back.");
        }
        if (outcome.StoppedEarly)
        {
            Log.Warning("Retrying was cut short by a limit, so some of the failures below might "
                        + "have been resolvable.");
        }
        if (!outcome.Ok && outcome.PhasesCommitted.Count > 0 && outcome.Applied > 0)
        {
            // Only when something actually landed. A phase can commit an empty batch — a
            // one-statement run whose statement failed commits its phase all the same — and telling
            // the operator to drop a database that is still untouched is worse than saying nothing.
            Log.Warning("The phases before it stay committed: the target is NOT empty any more.");
            Log.Warning("Drop and recreate it before running fb-restore again.");
        }
    }

    /// <summary>One block per failure: where, the verdict's evidence, then the engine's words.</summary>
    public static void PrintFailures(Outcome outcome, int maxErrors = 20)
    {
        if (outcome.Failures.Count == 0)
        {
            return;
        }
        var shown = outcome.Failures.Take(maxErrors).ToList();
        Log.Error($"{outcome.Failures.Count} statement(s) could not be applied:");
        foreach (var failure in shown)
        {
            var tries = failure.Attempts > 1 ? $", tried {failure.Attempts}x" : "";
            var detail = failure.Evidence.Length > 0
                ? $" ({failure.Evidence}{tries})"
                : $" ({Verdicts.Value(failure.Verdict)}{tries})";
            Log.Error($"  {failure.Where}{detail}");
            foreach (var line in failure.Message.Split('\n'))
            {
                Log.Error($"    {line}");
            }
            var hint = Hint(failure);
            if (hint.Length > 0)
            {
                Log.Error($"    hint: {hint}");
            }
        }
        if (outcome.Failures.Count > shown.Count)
        {
            Log.Error($"  …and {outcome.Failures.Count - shown.Count} more; --write-failed FILE writes them all");
        }
    }

    /// <summary>
    /// The two hints worth automating; everything else the engine says better. Matching on message
    /// text is fine here and nowhere else: a hint is advisory, and Firebird reports the key-size
    /// limit as a plain 42000 with no code of its own — the message is the only thing that
    /// distinguishes it. The target-aware key-size hint arrives with Phase R3.
    /// </summary>
    public static string Hint(Failure failure)
    {
        var message = failure.Message.ToLowerInvariant();
        if (message.Contains("transliterat"))
        {
            return "the connection charset cannot represent this text; try --charset";
        }
        return "";
    }

    /// <summary>
    /// The statements that failed, as a script that can be run again. Rendered by the same renderer
    /// fb-dump uses, so SET TERM blocks are right and both isql -i and fb-restore itself accept the
    /// file. Each statement is preceded by its diagnosis as comments, which the renderer passes
    /// through and the splitter skips. No timestamp: two identical runs write identical files.
    /// Returns how many failures were written.
    /// </summary>
    public static int WriteFailed(string path, IReadOnlyList<Failure> failures, string source, string database)
    {
        // Explicit \n appends: AppendLine would write \r\n on Windows and break the byte
        // contract the way the dump's house rule forbids anywhere.
        var header = "-- Statements fb-restore could not apply.\n"
            + $"-- Source:   {source}\n"
            + $"-- Target:   {database}\n"
            + "--";
        var items = new List<(string Sql, bool Psql)> { (header, false) };
        foreach (var failure in failures)
        {
            var note = $"-- {failure.Where}  [{Verdicts.Value(failure.Verdict)}]";
            foreach (var line in failure.Message.Split('\n'))
            {
                note += $"\n--   {line}";
            }
            items.Add((note, false));
            items.Add((failure.Planned.Stmt.Text, failure.Planned.Stmt.Psql));
        }
        var text = Renderer.Render(items);
        if (path == "-")
        {
            Console.Out.Write(text + "\n");
        }
        else
        {
            var target = Path.GetFullPath(path);
            var temporary = Path.Combine(Path.GetDirectoryName(target)!, "." + Path.GetFileName(target) + ".new");
            File.WriteAllText(temporary, text, new UTF8Encoding(false));
            File.Move(temporary, target, true);
            Log.Info($"{failures.Count} failed statement(s) written to {path}");
        }
        return failures.Count;
    }
}
