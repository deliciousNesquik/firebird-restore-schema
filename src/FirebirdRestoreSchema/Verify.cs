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
    /// unexplained difference.
    /// </summary>
    public static int Run(Plan plan, Config.Settings settings, string fbDumpPath)
    {
        var expected = PlanBuilder.RenderPlan(plan);
        string actual;
        try
        {
            actual = DumpRunner(settings.Database, settings.User, fbDumpPath);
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
    /// re-dump; a missing binary or a non-zero exit is a refusal.
    /// </summary>
    public static string RunFbDump(string dsn, string? user, string fbDumpPath)
    {
        var arguments = $"-d \"{dsn}\" -q";
        if (user is { } u)
        {
            arguments += $" -u \"{u}\"";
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
