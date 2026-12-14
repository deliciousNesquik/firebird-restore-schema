namespace FirebirdRestoreSchema;

public enum Verdict
{
    Fatal,     // stop: nothing later can succeed either
    InUse,     // retry, but only in a later transaction
    Retry,     // probably an ordering problem; try again while progress is made
    Exists,    // the object is already there; retrying changes nothing
    Hopeless,  // the statement itself is wrong for this database
}

/// <summary>What one engine error carries, and all the classifier reads. The provider adapter (R3)
/// implements it over <c>FbException</c>; the tests implement it over captured tuples.</summary>
public interface IEngineError
{
    string Message { get; }

    /// <summary>The standardised state, e.g. "42000" — the primary evidence, needing no pinned number.</summary>
    string? SqlState { get; }

    /// <summary>The DSQL code, e.g. -104 for a syntax error; null when the engine did not give one.</summary>
    int? SqlCode { get; }

    /// <summary>The ISC/GDS numbers, in the JRD block.</summary>
    IReadOnlyCollection<int> GdsCodes { get; }

    /// <summary>True for the driver's own interface errors — raised by the driver, not by the engine:
    /// nothing about the statement matters any more (the predecessor's InterfaceError check).</summary>
    bool DriverInterfaceError { get; }
}

/// <summary>
/// What a failed statement means. Every engine error arrives as one bare exception: the numbers say
/// everything, the class says nothing.
///
/// The classification is deliberately inverted: **anything not known to be fatal is retried.**
/// Enumerating every "the object does not exist yet" code is impossible from here — but the fixed
/// point in the engine disposes of a statement that cannot succeed anyway, so a code we fail to
/// recognise costs one extra attempt. Getting the *fatal* set right is what matters, because a
/// missed fatal is a doomed run hammering a dead connection.
///
/// SQLSTATE is the primary evidence: it is standardised, the provider exposes it, and it needs no
/// pinned number. The ISC codes refine it where Firebird funnels half of DDL into 42000.
///
/// There is deliberately **no matching on message text** in classification anywhere. It is version
/// and locale dependent, and it is the obvious shortcut, so this paragraph exists to stop it being
/// added later. (The report's hints are the one exception, and they are advisory.)
/// </summary>
public static class Verdicts
{
    // SQLSTATE classes that decide on their own.
    private static readonly string[] FatalStates = ["08", "28", "40"];      // connection, authorization, serialization
    private static readonly string[] HopelessStates = ["0A", "54"];         // feature not supported, limit exceeded
    private static readonly string[] ExistsStates = ["42S01", "42S11", "42S21"]; // table / index / column already exists

    // SQLCODE -104 is a syntax error: an unknown token does not become known on the second try.
    // Observed on a real restore, where three such statements were retried for nothing. Its
    // neighbour -204 stays retryable on purpose — Firebird uses it both for "Table unknown" and
    // for genuinely malformed DDL.
    private static readonly int[] HopelessSqlCodes = [-104];

    /// <summary>The verdict for one failure.</summary>
    public static Verdict Classify(IEngineError error)
    {
        if (error.DriverInterfaceError)
        {
            return Verdict.Fatal;
        }
        var codes = error.GdsCodes.ToHashSet();
        var state = error.SqlState ?? "";
        var stateClass = state.Length >= 2 ? state[..2] : state;
        if (codes.Overlaps(Isc.Fatal) || FatalStates.Contains(stateClass))
        {
            return Verdict.Fatal;
        }
        if (codes.Overlaps(Isc.InUse))
        {
            return Verdict.InUse;
        }
        if (ExistsStates.Contains(state))
        {
            return Verdict.Exists;
        }
        if (codes.Overlaps(Isc.Hopeless) || HopelessStates.Contains(stateClass))
        {
            return Verdict.Hopeless;
        }
        if (error.SqlCode is { } code && HopelessSqlCodes.Contains(code))
        {
            return Verdict.Hopeless;
        }
        return Verdict.Retry;
    }

    /// <summary>The engine's own words, unchanged: it says it better than we could.</summary>
    public static string Describe(IEngineError error) => error.Message.Trim();

    /// <summary>The numbers behind the verdict, for the failure report.</summary>
    public static string Evidence(IEngineError error)
    {
        var parts = new List<string>();
        if (error.SqlState is { } state)
        {
            parts.Add($"SQLSTATE {state}");
        }
        if (error.SqlCode is { } code)
        {
            parts.Add($"SQLCODE {code}");
        }
        var known = error.GdsCodes.Where(Isc.Known).Select(Isc.NameOf).ToList();
        if (known.Count > 0)
        {
            parts.Add(string.Join(", ", known));
        }
        return string.Join("; ", parts);
    }

    /// <summary>The verdict as the reports spell it (the predecessor's value strings).</summary>
    public static string Value(Verdict verdict) => verdict switch
    {
        Verdict.Fatal => "fatal",
        Verdict.InUse => "in use",
        Verdict.Retry => "retry",
        Verdict.Exists => "exists",
        Verdict.Hopeless => "hopeless",
        _ => verdict.ToString(),
    };
}

/// <summary>The Firebird error codes the restore recognises. The provider ships no symbolic constants
/// for engine errors — it hands over numbers — so the few codes worth naming are written down here.
///
/// **Nothing in the engine depends on this table being complete.** Retrying is the default and the
/// fixed point disposes of a statement that cannot succeed, so a missing code costs one extra
/// attempt. Only the FATAL set has to be right, and even there SQLSTATE catches connection loss and
/// authentication on its own.
///
/// Every code here is in the JRD block — 0x14000000 plus the ordinal in iberror.h — so code − BASE is
/// that ordinal and must stay inside the 14-bit range the block reserves. Port of the Python
/// predecessor's isc.py; the codes were cross-checked live in the R0 spike (isc_deadlock 335544336
/// under NO WAIT) and pinned by the captured corpus of test_errors.py.</summary>
public static class Isc
{
    public const int Base = 0x14000000;   // 335544320
    public const int Block = 0x4000;      // ordinals the JRD block reserves

    /// <summary>(symbol, code, verdict) — the verdict names a set; "" means the code carries no
    /// verdict of its own and only appears in messages.</summary>
    public static readonly (string Symbol, int Code, string Verdict)[] Table =
    [
        ("isc_bug_check", 335544333, "fatal"),          // the engine hit its own assertion
        ("isc_db_corrupt", 335544335, "fatal"),
        ("isc_deadlock", 335544336, "fatal"),           // under NO WAIT somebody else is writing
        ("isc_io_error", 335544344, "fatal"),
        ("isc_lock_conflict", 335544345, "fatal"),      // NO WAIT fired: concurrent DDL on the target
        ("isc_no_dup", 335544349, "hopeless"),          // duplicate key while building a unique index
        ("isc_no_meta_update", 335544351, ""),          // the umbrella: on its own it says nothing
        ("isc_no_priv", 335544352, "fatal"),            // the user cannot do DDL; that never improves
        ("isc_read_only_trans", 335544361, "fatal"),    // would mean our own TPB is wrong
        ("isc_unavailable", 335544375, "fatal"),
        ("isc_random", 335544382, ""),                  // free-form text carrier
        ("isc_sqlerr", 335544436, ""),                  // "SQL error code = @1"
        ("isc_obj_in_use", 335544453, "in_use"),        // a retry in the same transaction cannot help
        ("isc_login", 335544472, "fatal"),
        ("isc_dsql_error", 335544569, ""),              // "Dynamic SQL Error" prefix
        ("isc_network_error", 335544721, "fatal"),
        ("isc_shutdown", 335544741, "fatal"),
        ("isc_att_shutdown", 335544856, "fatal"),
    ];

    public static IReadOnlyDictionary<string, int> Codes { get; } =
        Table.ToDictionary(entry => entry.Symbol, entry => entry.Code, StringComparer.Ordinal);

    private static HashSet<int> SetOf(string verdict) =>
        [.. Table.Where(entry => entry.Verdict == verdict).Select(entry => entry.Code)];

    public static HashSet<int> Fatal { get; } = SetOf("fatal");
    public static HashSet<int> InUse { get; } = SetOf("in_use");
    public static HashSet<int> Hopeless { get; } = SetOf("hopeless");

    /// <summary>The code's ordinal in iberror.h.</summary>
    public static int Number(int code) => code - Base;

    public static bool IsJrd(int code) => code >= Base && code < Base + Block;

    public static bool Known(int code) => Table.Any(entry => entry.Code == code);

    /// <summary>The symbol for a code, or its number, so a report is readable either way.</summary>
    public static string NameOf(int code) =>
        Table.FirstOrDefault(entry => entry.Code == code).Symbol ?? code.ToString();
}
