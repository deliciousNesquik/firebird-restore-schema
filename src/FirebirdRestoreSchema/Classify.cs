using System.Text.RegularExpressions;

namespace FirebirdRestoreSchema;

/// <summary>What the classifier decided about one statement.</summary>
public sealed record Classification(
    Phase? Phase,             // null: no rule matched, or the statement is not ours to order
    string Category = "",     // a CategoryKeys value, or "dialect"/"charset"/"dml"/"isql"
    string Name = "",         // object name as written
    bool Executable = true,   // false: a client-side directive or a comment
    string Verdict = "ok",    // ok | unknown | forbidden
    string Reason = "");      // why it was refused or dropped

/// <summary>
/// Which apply phase a statement belongs to. The dump assigns a Phase while it generates a statement,
/// from catalog facts it already has. A tree records none of that — a file is just text — so the
/// restore reads the phase back out of the SQL. This is that reader, and it is a matcher, not a
/// parser: it looks at the leading words of a statement and nothing else. Port of the Python
/// predecessor's <c>fb_restore/classify.py</c>.
///
/// Two rules keep the matching honest: only the **head** is examined — everything from the first
/// depth-0 AS onward is ignored, so an ALTER TABLE inside a procedure body cannot reclassify the
/// CREATE that contains it; and only **bare** words can match a keyword, so a table called
/// "PRIMARY" or a trigger called "FOR" is read as a name.
///
/// What does not match the table is not guessed at: it is reported by file and line and stops the
/// run unless --allow-unknown is given.
/// </summary>
public static class Classifier
{
    // Statements that make no sense here, whatever the user meant. Never overridable:
    // fb-restore applies a schema to a database somebody else created, and it never removes anything.
    private static readonly (string[] Keys, string Why)[] Forbidden =
    [
        (["CREATE", "DATABASE"], "fb-restore never creates a database: create it first and pass -d"),
        (["CREATE", "SCHEMA"], "fb-restore never creates a database: create it first and pass -d"),
        (["DROP", "DATABASE"], "fb-restore never drops anything"),
        (["CONNECT"], "the input selects its own database; fb-restore connects with -d"),
    ];

    // isql client commands: meaningless to the server, dropped with a warning.
    private static readonly HashSet<string> Isql = new(StringComparer.Ordinal)
    {
        "AUTODDL", "BAIL", "BLOBDISPLAY", "COUNT", "ECHO", "HEADING", "LIST", "PLAN",
        "PLANONLY", "ROWCOUNT", "SQLDA_DISPLAY", "STATS", "TIME", "WARNINGS", "WIDTH",
    };
    private static readonly HashSet<string> IsqlVerbs = new(StringComparer.Ordinal)
    { "SHOW", "INPUT", "OUTPUT", "SHELL", "EDIT", "HELP", "QUIT", "EXIT" };
    private static readonly HashSet<string> TxVerbs = new(StringComparer.Ordinal) { "COMMIT", "ROLLBACK" };
    private static readonly HashSet<string> DmlVerbs = new(StringComparer.Ordinal) { "INSERT", "UPDATE", "DELETE", "MERGE" };

    private static readonly HashSet<string> IndexModifiers = new(StringComparer.Ordinal)
    { "UNIQUE", "ASC", "ASCENDING", "DESC", "DESCENDING" };
    private static readonly HashSet<string> DbTriggerEvents = new(StringComparer.Ordinal)
    { "CONNECT", "DISCONNECT", "TRANSACTION" };

    // COMMENT ON <kind> — two-word kinds first so the longer match wins.
    private static readonly (string[] Words, string Kind)[] CommentKinds =
    [
        (["EXTERNAL", "FUNCTION"], "external_function"),
        (["CHARACTER", "SET"], "collation"),
        (["PACKAGE", "BODY"], "package"),
        (["TABLE"], "table"), (["VIEW"], "view"), (["COLUMN"], "table"),
        (["DOMAIN"], "domain"), (["INDEX"], "index"), (["TRIGGER"], "trigger"),
        (["PROCEDURE"], "procedure"), (["FUNCTION"], "function"), (["PARAMETER"], "procedure"),
        (["EXCEPTION"], "exception"), (["SEQUENCE"], "generator"), (["GENERATOR"], "generator"),
        (["ROLE"], "role"), (["COLLATION"], "collation"), (["PACKAGE"], "package"),
        (["DATABASE"], "database"), (["FILTER"], "filter"), (["USER"], "user"),
        (["MAPPING"], "mapping"),
    ];

    private static readonly Regex CharsetComment =
        new("^--\\s*default\\s+character\\s+set\\s*:\\s*(\\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Dialect =
        new("^\\s*SET\\s+SQL\\s+DIALECT\\s+(\\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Numbers are not identifiers, so the dialect is read from the text, not the tokens.

    /// <summary>The phase, kind and object name of one statement.</summary>
    public static Classification Classify(Statement stmt)
    {
        if (stmt.Kind == Kind.Comment)
        {
            var found = CharsetComment.Match(stmt.Text);
            if (found.Success)
            {
                return new Classification(Phase.Dialect, "charset", found.Groups[1].Value, Executable: false);
            }
            return new Classification(null, "comment", Executable: false);
        }

        var head = Head(stmt.Text);
        if (head.Count == 0)
        {
            return new Classification(null, Verdict: "unknown", Reason: "no recognisable keyword");
        }
        var ws = Words(head);

        foreach (var (keys, why) in Forbidden)
        {
            if (At(ws, 0, keys))
            {
                return new Classification(null, Verdict: "forbidden", Reason: why);
            }
        }
        if (ws[0] == "DROP")
        {
            return new Classification(null, Verdict: "forbidden",
                Reason: "fb-restore applies a schema and never drops anything");
        }

        var directive = Directive(ws, head, stmt.Text);
        if (directive is not null)
        {
            return directive;
        }

        var (verb, rest) = Verb(ws);
        if (verb is null)
        {
            return new Classification(null, Verdict: "unknown", Reason: $"unexpected '{ws[0]}'");
        }
        return Object(verb, ws, head, rest);
    }

    /// <summary>
    /// Tokens before the body: everything from the first depth-0 AS is dropped. Unbounded, because the
    /// head itself can be long: a routine's parameters come before its AS, and EXTERNAL NAME … ENGINE —
    /// the only thing that tells a UDR from a PSQL routine — comes after them.
    /// </summary>
    public static List<Token> Head(string text)
    {
        var outList = new List<Token>();
        foreach (var token in Script.IterTokens(text, limit: null))
        {
            if (outList.Count > 0 && !token.Quoted && token.Depth == 0 && token.Word == "AS")
            {
                break;
            }
            outList.Add(token);
        }
        return outList;
    }

    /// <summary>Bare words only; a quoted identifier becomes "" so positions still line up.</summary>
    private static string[] Words(List<Token> head) => [.. head.Select(t => t.Quoted ? "" : t.Word)];

    private static string Name(List<Token> head, int at) => at >= 0 && at < head.Count ? head[at].Word : "";

    /// <summary>True when <paramref name="words"/> sits in <paramref name="ws"/> exactly at <paramref name="at"/>.</summary>
    private static bool At(string[] ws, int at, params string[] words)
    {
        if (at + words.Length > ws.Length)
        {
            return false;
        }
        for (var i = 0; i < words.Length; i++)
        {
            if (ws[at + i] != words[i])
            {
                return false;
            }
        }
        return true;
    }

    private static Classification? Directive(string[] ws, List<Token> head, string text)
    {
        // Client-side commands: recognised so they are never sent to the server.
        if (ws[0] == "SET" && ws.Length >= 3 && ws[1] == "SQL" && ws[2] == "DIALECT")
        {
            var found = Dialect.Match(text);
            return new Classification(Phase.Dialect, "dialect", found.Success ? found.Groups[1].Value : "",
                Executable: false);
        }
        if (ws[0] == "SET" && ws.Length >= 2 && ws[1] == "NAMES")
        {
            return new Classification(Phase.Dialect, "names", Name(head, 2), Executable: false);
        }
        if (ws[0] == "SET" && ws.Length >= 2 && ws[1] == "TRANSACTION")
        {
            return new Classification(null, "tx", Executable: false,
                Reason: "fb-restore manages its own transactions");
        }
        if (ws[0] == "SET" && ws.Length >= 2 && Isql.Contains(ws[1]))
        {
            return new Classification(null, "isql", Executable: false, Reason: "isql setting, ignored");
        }
        if (IsqlVerbs.Contains(ws[0]))
        {
            return new Classification(null, "isql", Executable: false, Reason: "isql command, ignored");
        }
        if (TxVerbs.Contains(ws[0]))
        {
            return new Classification(null, "tx", Executable: false,
                Reason: "fb-restore manages its own transactions");
        }
        return null;
    }

    /// <summary>The creating verb and where the object type starts. CREATE OR ALTER counts as one.</summary>
    private static (string? Verb, int At) Verb(string[] ws)
    {
        if (ws[0] == "CREATE" && At(ws, 1, "OR", "ALTER"))
        {
            return ("CREATE_OR_ALTER", 3);
        }
        if (ws[0] is "CREATE" or "RECREATE" or "ALTER" or "DECLARE" or "COMMENT" or "GRANT" or "REVOKE")
        {
            return (ws[0], 1);
        }
        if (DmlVerbs.Contains(ws[0]) || ws[0] == "EXECUTE")
        {
            return ("DML", 1);
        }
        return (null, 0);
    }

    private static Classification Object(string verb, string[] ws, List<Token> head, int at)
    {
        if (verb == "DML")
        {
            return new Classification(null, "dml");
        }
        if (verb is "GRANT" or "REVOKE")
        {
            return new Classification(Phase.Grant, "grant");
        }
        if (verb == "COMMENT")
        {
            return Comment(ws, head, at);
        }
        if (verb == "DECLARE")
        {
            if (At(ws, at, "EXTERNAL", "FUNCTION"))
            {
                return new Classification(Phase.Udf, "external_function", Name(head, at + 2));
            }
            if (At(ws, at, "FILTER"))
            {
                return new Classification(Phase.Udf, "filter", Name(head, at + 1));
            }
            return new Classification(null, Verdict: "unknown", Reason: "unknown DECLARE");
        }

        while (at < ws.Length && (IndexModifiers.Contains(ws[at]) || ws[at] is "GLOBAL" or "TEMPORARY"))
        {
            at++;
        }
        var what = at < ws.Length ? ws[at] : "";
        var name = Name(head, at + 1);

        if (what == "ROLE")
        {
            return new Classification(Phase.Role, "role", name);
        }
        if (what == "COLLATION")
        {
            return new Classification(Phase.Collation, "collation", name);
        }
        if (what == "CHARACTER" && At(ws, at, "CHARACTER", "SET"))
        {
            return new Classification(Phase.CharacterSet, "collation", Name(head, at + 2));
        }
        if (what == "DATABASE")
        {
            return new Classification(Phase.Dialect, "database");
        }
        if (what is "SEQUENCE" or "GENERATOR")
        {
            return new Classification(Phase.Generator, "generator", name);
        }
        if (what == "EXCEPTION")
        {
            return new Classification(Phase.Exception, "exception", name);
        }
        if (what == "DOMAIN")
        {
            return new Classification(Phase.Domain, "domain", name);
        }
        if (what == "TABLE")
        {
            return Table(verb, ws, head, at + 1);
        }
        if (what == "INDEX")
        {
            return verb == "ALTER"
                ? new Classification(Phase.IndexState, "index", name)
                : new Classification(Phase.Index, "index", name);
        }
        if (what == "VIEW")
        {
            return new Classification(Phase.View, "view", name);
        }
        if (what == "PACKAGE")
        {
            return At(ws, at + 1, "BODY")
                ? new Classification(Phase.Routine, "package", Name(head, at + 2))
                : new Classification(Phase.RoutineStub, "package", name);
        }
        if (what is "PROCEDURE" or "FUNCTION")
        {
            var kind = what.ToLowerInvariant();
            // A routine in an external engine is header-only: it has no body to defer,
            // so it belongs with the stubs, exactly where fb-dump puts it.
            var external = ws.Contains("EXTERNAL") && ws.Contains("ENGINE");
            return new Classification(external ? Phase.RoutineStub : Phase.Routine, kind, name);
        }
        if (what == "TRIGGER")
        {
            return new Classification(TriggerPhase(ws[(at + 2)..]), "trigger", name);
        }
        return new Classification(null, Verdict: "unknown",
            Reason: $"unknown object type {(what.Length > 0 ? what : "?")}");
    }

    /// <summary>
    /// DML triggers run first, DDL and database triggers last. The dump writes table triggers in the
    /// modern form — <c>ACTIVE AFTER UPDATE POSITION 1 ON &lt;relation&gt;</c>, no FOR — which the
    /// contract goldens pinned (the predecessor's rule knew only the FOR form and filed the modern
    /// ones late); a FOR in a hand-edited file is the legacy form. A database trigger carries ON with
    /// a connection/transaction event. Anything unrecognised goes to the late phase: a trigger
    /// created there can be wrong, but it cannot fire on the rest of the restore.
    /// </summary>
    private static Phase TriggerPhase(string[] rest)
    {
        if (rest.Contains("FOR"))
        {
            return Phase.Trigger;
        }
        if (rest.Contains("ON") && rest.Any(DbTriggerEvents.Contains))
        {
            return Phase.TriggerDdl;
        }
        if (rest.Contains("ON") && rest.Any(e => e is "INSERT" or "UPDATE" or "DELETE"))
        {
            return Phase.Trigger;
        }
        return Phase.TriggerDdl;
    }

    private static Classification Comment(string[] ws, List<Token> head, int at)
    {
        if (!At(ws, at, "ON"))
        {
            return new Classification(null, Verdict: "unknown", Reason: "COMMENT without ON");
        }
        at++;
        foreach (var (words, kind) in CommentKinds)
        {
            if (At(ws, at, words))
            {
                // COMMENT ON DATABASE has no subject: the next word is already IS.
                var name = kind == "database" ? "" : Name(head, at + words.Length);
                return new Classification(Phase.Comment, kind, name);
            }
        }
        return new Classification(Phase.Comment, "comment", Name(head, at));
    }

    /// <summary>CREATE TABLE, and the four different things ALTER TABLE can be.</summary>
    private static Classification Table(string verb, string[] ws, List<Token> head, int at)
    {
        var name = Name(head, at);
        if (verb != "ALTER")
        {
            return new Classification(Phase.Table, "table", name);
        }
        at++;
        var action = at < ws.Length ? ws[at] : "";
        if (action == "ADD")
        {
            var rest = ws[(at + 1)..];
            if (rest.Length >= 1 && rest[0] == "CONSTRAINT")
            {
                rest = rest[2..]; // skip the constraint's own name
            }
            if (At(rest, 0, "PRIMARY", "KEY") || (rest.Length >= 1 && rest[0] == "UNIQUE"))
            {
                return new Classification(Phase.Key, "table", name);
            }
            if (rest.Length >= 1 && rest[0] == "CHECK")
            {
                return new Classification(Phase.Check, "table", name);
            }
            if (At(rest, 0, "FOREIGN", "KEY"))
            {
                return new Classification(Phase.ForeignKey, "table", name);
            }
        }
        return new Classification(Phase.TableAlter, "table", name);
    }
}
