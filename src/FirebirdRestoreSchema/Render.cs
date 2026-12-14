namespace FirebirdRestoreSchema;

/// <summary>
/// Turns a file's statements into runnable <c>isql</c> text.
/// The statements arrive without terminators and without <c>SET TERM</c>; both are added here.
/// Consecutive PSQL statements share one <c>SET TERM</c> block; everything else ends with <c>;</c>.
/// A statement starting with <c>--</c> is a comment and is emitted verbatim.
/// </summary>
/// <remarks>
/// Deterministic: the same statements give the same text on every platform. The lines are joined with
/// an explicit <c>\n</c> (never <see cref="Environment.NewLine"/>), and a statement is trimmed with the
/// runtime's whitespace set (<see cref="string.Trim()"/>), which does not include U+001C..U+001F.
/// Verbatim copy of the dump's Renderer — the Python predecessor carries the same copy; the contract
/// tests keep the copies from drifting. It takes tuples, not the model's Statement: the renderer's
/// contract is exactly (text, psql), and the plan hands it precisely that.
/// </remarks>
public static class Renderer
{
    // Candidates for the PSQL terminator, in preference order. A body may legally contain '^' inside
    // a string literal or a comment, which would end the statement early, so the terminator is chosen
    // per document from characters the bodies lack.
    const string Terminators = "^~@#!%";

    /// <summary>Drops the terminator the catalog sometimes leaves at the end of a body.</summary>
    static string StripTerminator(string text)
    {
        text = text.TrimEnd();
        return text.Length > 0 && Terminators.Contains(text[^1]) ? text[..^1].TrimEnd() : text;
    }

    /// <summary>The first candidate that no PSQL body contains; <c>^</c> again when the bodies hold all six.</summary>
    static char Terminator(List<(string Sql, bool Psql)> statements)
    {
        var bodies = string.Concat(statements.Where(s => s.Psql).Select(s => StripTerminator(s.Sql)));
        return Terminators.FirstOrDefault(c => !bodies.Contains(c), Terminators[0]);
    }

    /// <summary>True if a trailing <c>--</c> comment would swallow a terminator on the same line.</summary>
    static bool EndsInLineComment(string text)
    {
        var last = text[(text.LastIndexOf('\n') + 1)..];
        var comment = last.IndexOf("--", StringComparison.Ordinal);
        return comment >= 0 && last.AsSpan(0, comment).Count('\'') % 2 == 0;
    }

    /// <summary>Turns one file's statements into text; every statement ends with a single <c>\n</c>.</summary>
    public static string Render(IEnumerable<(string Sql, bool Psql)> statements)
    {
        var items = statements.ToList();
        var term = Terminator(items);
        var output = new List<string>();
        var inPsql = false;
        foreach (var (sql, psql) in items)
        {
            var text = sql.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (text.StartsWith("--", StringComparison.Ordinal))
            {
                if (inPsql)
                {
                    output.Add($"SET TERM ; {term}");
                    output.Add("");
                    inPsql = false;
                }

                output.Add(text);
                output.Add("");
                continue;
            }

            if (psql && !inPsql)
            {
                output.Add($"SET TERM {term} ;");
                output.Add("");
                inPsql = true;
            }
            else if (!psql && inPsql)
            {
                output.Add($"SET TERM ; {term}");
                output.Add("");
                inPsql = false;
            }

            if (psql)
            {
                // The terminator sits on its own line: a body ending in a line comment would otherwise swallow it.
                output.Add(StripTerminator(text));
                output.Add(term.ToString());
                output.Add("");
            }
            else
            {
                var body = text.TrimEnd(';').TrimEnd();
                if (EndsInLineComment(body))
                {
                    output.Add(body);
                    output.Add(";");
                    output.Add("");
                }
                else
                {
                    output.Add(body + ";");
                    output.Add("");
                }
            }
        }

        if (inPsql)
        {
            output.Add($"SET TERM ; {term}");
            output.Add("");
        }

        return string.Join("\n", output);
    }
}
