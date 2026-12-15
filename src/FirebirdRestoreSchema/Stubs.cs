namespace FirebirdRestoreSchema;

/// <summary>
/// Header-only routines, so a body never waits for another body. The dump's single script creates
/// every PSQL routine twice: first as a header with an empty body, then with the real one. That is
/// what makes call order irrelevant, including for mutually recursive routines. A *tree* has no
/// stubs — a file is the whole object — so the restore makes them itself. Port of the Python
/// predecessor's <c>fb_restore/stubs.py</c>.
///
/// The cut is at the **first** AS at parenthesis depth zero. The dump's own renderer cuts at the
/// last AS, which is right only for its input (a body-less header); applied to a real body it
/// would cut at the last AS, and a body may well contain one.
/// </summary>
public static class Stubs
{
    private static readonly string[] Verbs = ["CREATE OR ALTER ", "RECREATE ", "CREATE ", "ALTER "];
    private const string Deterministic = " DETERMINISTIC";

    /// <summary>
    /// The header-only form of a PSQL routine, or null when there is nothing to make. Null for a
    /// package (its header statement already *is* the stub), for a routine in an external engine
    /// (header-only by nature), and for a body whose separator cannot be found — that last one is
    /// what the deferred retries are for. The stub body is selectable wherever the real routine is
    /// (SUSPEND present): views and procedures whose bodies SELECT from it compile against the
    /// stub, and the R5 live gate measured a 1,500+-statement cascade when the stub was not. The
    /// dump's own script stubs are non-selectable by design and lean on the same fixed point this
    /// engine runs — the restore deliberately diverges from that spelling (pinned in the contract
    /// tests: same headers, selectable bodies).
    /// </summary>
    public static Statement? StubFor(Planned planned)
    {
        if (planned.Category is not ("procedure" or "function") || planned.Phase is not Phase.Routine)
        {
            return null;
        }
        var text = planned.Stmt.Text;
        var cut = BodyStart(text);
        if (cut is null)
        {
            return null;
        }

        var header = text[..cut.Value].TrimEnd();
        foreach (var verb in Verbs)
        {
            if (header.StartsWith(verb, StringComparison.OrdinalIgnoreCase))
            {
                header = "CREATE OR ALTER " + header[verb.Length..];
                break;
            }
        }
        // The dump builds its own stub from a body-less header, which never carries DETERMINISTIC;
        // dropping it here keeps the two stubs identical.
        if (header.EndsWith(Deterministic, StringComparison.OrdinalIgnoreCase))
        {
            header = header[..^Deterministic.Length].TrimEnd();
        }

        var body = Selectable(text[cut.Value..]) ? "BEGIN\n  SUSPEND;\nEND" : "BEGIN\nEND";
        var origin = new Origin(planned.Stmt.Origin.Source, planned.Stmt.Origin.Line, planned.Stmt.Origin.Index);
        return new Statement($"{header}\nAS\n{body}", true, origin);
    }

    /// <summary>
    /// Position of the first depth-0 AS token, or null if there is none. Unbounded on purpose: a
    /// reporting procedure can declare dozens of parameters and dozens of output columns before its
    /// body starts, and a token limit here would report a body separator that is merely far away as
    /// one that is missing.
    /// </summary>
    private static int? BodyStart(string text)
    {
        foreach (var token in Script.IterTokens(text, limit: null))
        {
            if (!token.Quoted && token.Depth == 0 && token.Word == "AS")
            {
                return token.Pos;
            }
        }
        return null;
    }

    /// <summary>
    /// A procedure is selectable exactly when its body contains SUSPEND, which is how the engine
    /// sets RDB$PROCEDURE_TYPE — and the stub must be selectable whenever the real routine is:
    /// views and procedures whose bodies SELECT from it compile against the stub, and a
    /// non-selectable stub fails them with "Procedure X is not selectable" — the cascade the R5
    /// live gate measured at 1500+ statements on the real Reid schema. The predecessor's SUSPEND
    /// variant was the load-bearing spelling; the dump's own script stubs are non-selectable and
    /// lean on the same fixed point this engine runs.
    /// </summary>
    private static bool Selectable(string body) =>
        Script.IterTokens(body, limit: null).Any(t => t.Word == "SUSPEND" && !t.Quoted);
}