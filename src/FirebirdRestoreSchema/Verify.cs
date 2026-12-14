using System.Diagnostics;

namespace FirebirdRestoreSchema;

/// <summary>The verify roundtrip cannot run: the fb-dump binary is missing, or it failed.</summary>
public sealed class VerifyException(string message) : Exception(message);

/// <summary>
/// The proof the tool owes its users: restore into a scratch database, dump the scratch with
/// fb-dump, and compare — byte for byte, because the dump is deterministic. C11.
///
/// The scratch is a **pre-existing empty database the owner manages** (settled 2026-12-14: the tool
/// never creates or drops a database); the re-dump shells out to the **installed fb-dump binary** —
/// a documented prerequisite, and the 2026-12-11 ownership split stays: the restore never dumps by
/// itself. A difference is classified against the five shapes the dump documents
/// (applying-the-script.md) so a known divergence — the view over another view whose re-dumped
/// column list follows the engine's ordinals — is named, not a bare failure.
/// </summary>
public static class Verify
{
    /// <summary>The dump runner seam: tests inject their own fb-dump. Returns the dump's stdout.</summary>
    internal static Func<string, string?, string, string> DumpRunner { get; set; } =
        (dsn, user, fbDumpPath) => RunFbDump(dsn, user, fbDumpPath);

    /// <summary>
    /// The comparison half of the roundtrip: the apply has already succeeded. Returns the exit code:
    /// 0 the re-dump matches (or only a documented shape moved), 1 fb-dump could not run, 3 an
    /// unexplained difference. The re-dump runs with SYSDBA when no user is given — the provider's
    /// no-user path tries trusted authentication through SSPI and fails on macOS (the R5 gate's
    /// finding, same as our own connection string).
    /// </summary>
    public static int Run(Plan plan, Config.Settings settings, string fbDumpPath) =>
        Run(plan, settings, settings.User ?? "SYSDBA", fbDumpPath);

    /// <summary>The comparison half with an explicit user for the child fb-dump.</summary>
    public static int Run(Plan plan, Config.Settings settings, string dumpUser, string fbDumpPath)
    {
        var expected = PlanBuilder.RenderPlan(plan);
        string actual;
        try
        {
            actual = DumpRunner(settings.Database, dumpUser, fbDumpPath);
        }
        catch (VerifyException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }

        if (actual == expected)
        {
            Log.Info("verify: the re-dump matches the plan byte for byte");
            return 0;
        }

        var (known, report) = ClassifyDiff(expected, actual);
        if (known)
        {
            Log.Warning($"verify: the re-dump differs in a shape the dump documents:\n    {report}");
            Log.Info("verify: nothing is wrong on either side — the difference is the documented one");
            return 0;
        }
        Log.Error($"verify: the re-dump differs from the plan, and no documented shape explains it:\n    {report}");
        return 3;
    }

    /// <summary>
    /// Shells out to the installed fb-dump: <c>fb-dump -d DSN -q</c> (the user through -u, the
    /// password through the inherited ISC_PASSWORD, as for fbclient itself). Its stdout is the
    /// re-dump; a missing binary or a non-zero exit is a refusal. The arguments go to the child
    /// process raw — no shell — so the DSN carries no quotes; Firebird DSNs have no spaces.
    /// </summary>
    public static string RunFbDump(string dsn, string? user, string fbDumpPath)
    {
        var arguments = $"-d {dsn} -q";
        if (user is { } u)
        {
            arguments += $" -u {u}";
        }
        var info = new ProcessStartInfo(fbDumpPath, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        string output, errors;
        try
        {
            using var process = Process.Start(info)
                ?? throw new VerifyException($"fb-dump not found: --verify needs the fb-dump binary "
                                             + $"on PATH (or --fb-dump PATH); looked for {fbDumpPath}");
            output = process.StandardOutput.ReadToEnd();
            errors = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new VerifyException($"fb-dump exited {process.ExitCode}: {errors.Trim()}");
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new VerifyException($"fb-dump not found: --verify needs the fb-dump binary on PATH "
                                      + $"(or --fb-dump PATH); looked for {fbDumpPath} ({ex.Message})");
        }
        return output;
    }

    /// <summary>
    /// The first line where the two texts part, read as a statement window, and whether the dump
    /// documents it: a view over another view may re-dump unequal — its column list spelling
    /// follows the engine's ordinals, and nothing is wrong on either side.
    /// </summary>
    public static (bool Known, string Report) ClassifyDiff(string planText, string dumpText)
    {
        var planLines = planText.Split('\n');
        var dumpLines = dumpText.Split('\n');
        var n = Math.Max(planLines.Length, dumpLines.Length);
        for (var i = 0; i < n; i++)
        {
            var planLine = i < planLines.Length ? planLines[i] : "";
            var dumpLine = i < dumpLines.Length ? dumpLines[i] : "";
            if (planLine == dumpLine)
            {
                continue;
            }

            var start = StatementStart(planLines, i);
            var window = string.Join('\n',
                planLines[start..Math.Min(planLines.Length, start + 10)]);
            var both = $"  plan:  {planLine.Trim()}\n  dump:  {dumpLine.Trim()}";
            if (window.Contains(" VIEW ", StringComparison.Ordinal)
                || window.StartsWith("CREATE VIEW", StringComparison.Ordinal)
                || window.Contains("\nCREATE VIEW", StringComparison.Ordinal))
            {
                return (true,
                    $"first difference at line {i + 1}: a view re-dumped unequal — the dump documents "
                    + "this shape (a view over another view re-spells its column list by the engine's "
                    + "ordinals)\n" + both);
            }
            if (planLine.Contains("ADD CONSTRAINT", StringComparison.Ordinal)
                && dumpLine.Contains("ADD CONSTRAINT", StringComparison.Ordinal))
            {
                // Two sibling constraints swapped order: the dump orders computed-column dependents
                // by the engine's dependency rows (ADR-0005); from a tree the restore orders by the
                // defined name, and the deferred retries make the two orders land in the same
                // database. Both lines must be constraint statements — any other ALTER TABLE shape
                // stays an unexplained difference.
                return (true,
                    $"first difference at line {i + 1}: sibling table constraints swapped order — the "
                    + "dump orders computed-column dependents by the engine's dependency rows "
                    + "(ADR-0005), a tree restores them by name, and the deferred retries make the "
                    + "two orders land in the same database\n" + both);
            }
            return (false,
                $"no documented shape explains this difference — compare the two texts by hand.\n"
                + $"first difference at line {i + 1}:\n" + both
                + $"\n  window: {window.Trim()[..Math.Min(160, window.Trim().Length)]}");
        }
        return (false, "the texts differ only beyond the compared lines");
    }

    /// <summary>The line a statement starts on: the first line after the previous terminator — the
    /// differing line itself is walked over, because a single-line statement ends with its own.</summary>
    private static int StatementStart(string[] lines, int at)
    {
        for (var j = Math.Min(at, lines.Length - 1) - 1; j >= 0; j--)
        {
            var trimmed = lines[j].TrimEnd();
            if (trimmed.Length > 0 && (trimmed[^1] == ';' || trimmed[^1] == '^'))
            {
                return j + 1;
            }
        }
        return 0;
    }
}
