using System.Text;

namespace FirebirdRestoreSchema;

/// <summary>
/// The shared data types of the input and the plan, carrying over the Python predecessor's
/// <c>fb_restore/model.py</c>: a <see cref="Statement"/> is one runnable statement with the file and
/// line it came from, a <see cref="Planned"/> statement adds the phase it was classified into, and a
/// <see cref="Plan"/> is the whole input in apply order.
/// </summary>
public static class Model
{
    /// <summary>The phase's name as the skip vocabulary and the reports spell it: lower case, underscores.</summary>
    public static string PhaseName(Phase? phase)
    {
        if (phase is null)
        {
            return "";
        }
        var name = phase.ToString()!;
        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]))
            {
                sb.Append('_');
            }
            sb.Append(char.ToLowerInvariant(name[i]));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Sort key of a statement with no phase: after everything fb-dump can emit. Not a member of
    /// <see cref="Phase"/> — the enum stays byte-identical to the dump's.
    /// </summary>
    public const int Last = (int)Phase.Grant + 1;

    /// <summary>
    /// Category keys of a dump tree, in the order fb-dump walks them. A tree is read in this order so
    /// that the plan matches the single script fb-dump would have written for the same schema.
    /// </summary>
    public static readonly string[] CategoryKeys =
    [
        "role", "collation", "external_function", "generator", "exception", "domain",
        "table", "index", "function", "view", "procedure", "package", "trigger",
    ];

    /// <summary>
    /// What <c>--type</c> accepts, from fb-dump's own aliases: the same words its <c>--list</c> prints.
    /// Ordinal lookup — names and aliases are ASCII and case is the caller's business (resolved like
    /// fb-dump's, lowercase).
    /// </summary>
    public static readonly Dictionary<string, string> TypeAliases = new(StringComparer.Ordinal)
    {
        ["role"] = "role",
        ["collation"] = "collation",
        ["external_function"] = "external_function",
        ["generator"] = "generator",
        ["exception"] = "exception",
        ["domain"] = "domain",
        ["table"] = "table",
        ["index"] = "index",
        ["function"] = "function",
        ["view"] = "view",
        ["procedure"] = "procedure",
        ["package"] = "package",
        ["trigger"] = "trigger",
        ["external-function"] = "external_function",
        ["udf"] = "external_function",
        ["sequence"] = "generator",
        ["proc"] = "procedure",
    };
}

/// <summary>What a chunk of the input is.</summary>
public enum Kind
{
    Sql,        // executable
    Comment,    // a "--" line: printed, never sent to the server
    Directive,  // a client-side command (SET TERM, SET SQL DIALECT, isql)
}

/// <summary>
/// Where a statement came from. <see cref="Origin.Index"/> is its position over the whole input and is
/// the statement's identity: failures are reported in that order.
/// </summary>
public sealed record Origin(string Source, int Line, int Index = 0)
{
    public override string ToString() => $"{Source}:{Line}";
}

/// <summary>One statement, terminator removed, exactly as the renderer wants it back.</summary>
public sealed record Statement(
    string Text,
    bool Psql,                // was inside a SET TERM block (or recovered as one)
    Origin Origin,
    Kind Kind = Kind.Sql,
    bool Recovered = false);  // body reconstructed without a SET TERM block

/// <summary>A statement with the phase it was classified into.</summary>
public sealed record Planned(
    Statement Stmt,
    Phase? Phase,             // null: nothing in the table matched
    string Category = "",     // a CategoryKeys value, or "dialect"/"dml"/…
    string Name = "",         // object name as written
    bool Executable = true,   // false for client-side directives and comments
    bool Synthetic = false)   // a stub fb-restore made up
{
    /// <summary>The apply order: the phase, or <see cref="Model.Last"/> for the unclassified.</summary>
    public int SortKey => Phase is null ? Model.Last : (int)Phase;
}

/// <summary>The whole input, in apply order.</summary>
public sealed record Plan(
    IReadOnlyList<Planned> Statements,
    int? Dialect = null,          // from SET SQL DIALECT n
    string? Charset = null,       // from "-- Default character set: X"
    // Default null! — Build always supplies it; the ad-hoc constructions in tests that omit it never read it.
    IReadOnlyList<string> Missing = null!)    // names asked for that the input does not define
{
    /// <summary>The statements a restore would send to the server: directives and comments are not.</summary>
    public IEnumerable<Planned> Executable() => Statements.Where(p => p.Executable);
}
