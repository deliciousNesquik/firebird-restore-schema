using System.Text;

namespace FirebirdRestoreSchema;

/// <summary>The input cannot be split: an unterminated literal, comment or body.</summary>
public sealed class SplitException(string message, string source, int line)
    : Exception($"{source}:{line}: {message}")
{
    public string ScriptSource { get; } = source;
    public int Line { get; } = line;
}

/// <summary>A bare word or quoted identifier in the head of a statement.</summary>
public sealed record Token(string Word, bool Quoted, int Depth, int Pos);

/// <summary>The statements of one script, plus the warnings the split made.</summary>
public sealed class SplitResult
{
    public List<Statement> Statements { get; } = [];
    public List<string> Warnings { get; } = [];
}

/// <summary>
/// Split a .sql script back into statements. This is the inverse of the dump's render: it must accept
/// everything that writes — SET TERM blocks whose terminator is chosen per document from
/// <c>^~@#!%</c>, terminators on their own line, <c>--</c> lines emitted verbatim with no terminator at
/// all — and it must also survive a file somebody edited by hand. Port of the Python predecessor's
/// <c>fb_restore/script.py</c>; the rules that earn their complexity:
///
/// Alternative literals (<c>q'{{it's}}'</c>, Firebird 3+): ignoring them is not neutral, it corrupts —
/// the apostrophe in <c>it's</c> is not doubled, so a naive scanner leaves the literal there, and the
/// next terminator cuts the statement in half, silently, producing two invalid statements.
///
/// PSQL recovery: a hand-edited file may define a routine with no SET TERM around it. Split on bare
/// <c>;</c> that body becomes a pile of fragments, and applying them creates half-objects, so a
/// BEGIN/END counter holds the statement together. It engages only when the file already lacks the
/// SET TERM fb-dump always writes, it always warns, and the result must end in END.
/// </summary>
public static class Script
{
    static readonly HashSet<char> IdentSet = new("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_$");
    static readonly HashSet<char> IdentStartSet = new("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_$");
    static readonly Dictionary<char, char> AltClosers = new() { ['('] = ')', ['{'] = '}', ['['] = ']', ['<'] = '>' };

    // Heads after which a depth-0 AS introduces a PSQL body (used by recovery only).
    static readonly HashSet<string> PsqlObjects = new(StringComparer.Ordinal) { "PROCEDURE", "FUNCTION", "TRIGGER", "PACKAGE" };
    static readonly HashSet<string> PsqlVerbs = new(StringComparer.Ordinal) { "CREATE", "RECREATE", "ALTER", "EXECUTE" };

    /// <summary>
    /// Bare words and quoted identifiers of <paramref name="text"/>, skipping literals and comments.
    /// Only what the classifier needs: numbers, operators and string contents are not reported, so a
    /// keyword can never be matched inside a literal, and a quoted identifier is never mistaken for
    /// one (<paramref name="quoted"/> says which it is).
    ///
    /// <paramref name="limit"/> is for a *peek* at the first few words. Anything that has to find
    /// something — the last word of a statement, the end of a body — passes <c>null</c>: a parameter
    /// list can be arbitrarily long, and a limit there silently turns "not found yet" into "not
    /// there" (the defect that forced the predecessor's 1.0.1). The tests pin both sides of this.
    /// </summary>
    public static IEnumerable<Token> IterTokens(string text, int? limit = 32)
    {
        var i = 0;
        var n = text.Length;
        var depth = 0;
        var seen = 0;
        while (i < n && (limit is null || seen < limit))
        {
            var ch = text[i];
            if (ch == '-' && text.AsSpan(i).StartsWith("--", StringComparison.Ordinal))
            {
                i = LineEnd(text, i);
            }
            else if (ch == '/' && text.AsSpan(i).StartsWith("/*", StringComparison.Ordinal))
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? n : end + 2;
            }
            else if (ch == '\'')
            {
                var end = StringEnd(text, i);
                if (end < 0)
                {
                    // Cannot happen on split input — the splitter refuses unterminated literals
                    // before a chunk exists. Break instead of the Python fallthrough.
                    yield break;
                }
                i = end;
            }
            else if (ch == '"')
            {
                var end = QuotedEnd(text, i);
                if (end < 0)
                {
                    yield break;
                }
                yield return new Token(text[(i + 1)..(end - 1)].Replace("\"\"", "\""), true, depth, i);
                seen++;
                i = end;
            }
            else if (ch == '(')
            {
                depth++;
                i++;
            }
            else if (ch == ')')
            {
                depth--;
                i++;
            }
            else if (IdentStartSet.Contains(ch))
            {
                var end = WordEnd(text, i);
                var word = text[i..end];
                if (word.Length == 1 && (word == "q" || word == "Q") && end < n && text[end] == '\'')
                {
                    var next = AltStringEnd(text, end);
                    if (next < 0)
                    {
                        yield break;
                    }
                    i = next;
                    continue;
                }
                yield return new Token(word.ToUpperInvariant(), false, depth, i);
                seen++;
                i = end;
            }
            else
            {
                i++;
            }
        }
    }

    /// <summary>The statements of one script, in file order. <paramref name="startIndex"/> continues the
    /// numbering across the files of a tree, so a statement's index is its position in the whole input.</summary>
    public static SplitResult Split(string text, string source, int startIndex = 0, bool recover = true)
    {
        text = Normalise(text);
        var starts = Lines(text);
        var result = new SplitResult();
        var index = startIndex;

        int LineAt(int pos)
        {
            var i = Array.BinarySearch(starts, pos);
            return i >= 0 ? i + 1 : ~i; // bisect_right: the 1-based line of a position
        }

        void Flush(string raw, int at, bool psql, bool recovered, bool commentsOnly = false)
        {
            var made = StatementsFor(raw, source, LineAt(at), psql, recovered, commentsOnly);
            foreach (var stmt in made)
            {
                result.Statements.Add(Reindex(stmt, index));
                index++;
            }
        }

        var i = 0;
        var n = text.Length;
        var term = ";";
        var begin = 0;
        var seenBegin = false;
        var guard = false;
        var depth = 0;
        var start = 0;
        while (i < n)
        {
            var ch = text[i];
            if (text.AsSpan(i).StartsWith(term, StringComparison.Ordinal)
                && (!guard || (seenBegin && begin <= 0)))
            {
                var raw = text[start..i];
                var oldTerm = term;
                var newTerm = NewTerminator(raw);
                if (newTerm is not null)
                {
                    // The directive itself is consumed; anything written above it is not.
                    Flush(raw, start, psql: false, recovered: false, commentsOnly: true);
                    term = newTerm;
                }
                else
                {
                    if (guard && raw.Trim().Length > 0 && !EndsInEnd(raw))
                    {
                        throw new SplitException("looks like a PSQL body but does not end in END; wrap it in SET TERM",
                            source, LineAt(start));
                    }
                    if (guard)
                    {
                        result.Warnings.Add($"{source}:{LineAt(start)}: PSQL body read without a SET TERM block");
                    }
                    Flush(raw, start, psql: term != ";" || guard, recovered: guard);
                }
                i += oldTerm.Length;
                (start, begin, seenBegin, guard, depth) = (i, 0, false, false, 0);
                continue;
            }

            if (ch == '-' && text.AsSpan(i).StartsWith("--", StringComparison.Ordinal))
            {
                i = LineEnd(text, i);
            }
            else if (ch == '/' && text.AsSpan(i).StartsWith("/*", StringComparison.Ordinal))
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    throw new SplitException("unterminated block comment", source, LineAt(i));
                }
                i = end + 2;
            }
            else if (ch == '\'')
            {
                var end = StringEnd(text, i);
                if (end < 0)
                {
                    throw new SplitException("unterminated string literal", source, LineAt(i));
                }
                i = end;
            }
            else if (ch == '"')
            {
                var end = QuotedEnd(text, i);
                if (end < 0)
                {
                    throw new SplitException("unterminated quoted identifier", source, LineAt(i));
                }
                i = end;
            }
            else if (ch == '(')
            {
                depth++;
                i++;
            }
            else if (ch == ')')
            {
                depth--;
                i++;
            }
            else if (IdentStartSet.Contains(ch))
            {
                var end = WordEnd(text, i);
                var word = text[i..end];
                if (word.Length == 1 && (word == "q" || word == "Q") && end < n && text[end] == '\'')
                {
                    var next = AltStringEnd(text, end);
                    if (next < 0)
                    {
                        throw new SplitException("unterminated alternative string literal", source, LineAt(i));
                    }
                    i = next;
                    continue;
                }
                var upper = word.ToUpperInvariant();
                if (upper is "BEGIN" or "CASE")
                {
                    begin++;
                    seenBegin = true;
                }
                else if (upper == "END")
                {
                    begin--;
                }
                else if (upper == "AS" && depth == 0 && recover && term == ";" && !guard)
                {
                    guard = PsqlHead(text[start..i]);
                }
                i = end;
            }
            else
            {
                i++;
            }
        }

        var tail = text[start..];
        if (tail.Trim().Length > 0)
        {
            if (guard && !EndsInEnd(tail))
            {
                throw new SplitException("looks like a PSQL body but does not end in END; wrap it in SET TERM",
                    source, LineAt(start));
            }
            var made = Flush2(tail, start, psql: term != ";" || guard, recovered: guard);
            if (made.Any(stmt => stmt.Kind == Kind.Sql))
            {
                result.Warnings.Add($"{source}:{LineAt(start)}: statement not terminated");
            }
        }
        return result;

        List<Statement> Flush2(string raw, int at, bool psql, bool recovered) // the tail flush shares the same reindexing
        {
            var made = StatementsFor(raw, source, LineAt(at), psql, recovered, commentsOnly: false);
            foreach (var stmt in made)
            {
                result.Statements.Add(Reindex(stmt, index));
                index++;
            }
            return made;
        }
    }

    /// <summary>
    /// The named <c>:variable</c> markers of a PSQL body, outside string literals and comments.
    /// The engine returns them as named input parameters when a CREATE PROCEDURE is prepared
    /// through the API, and expects the client to supply (ignored) values for them — isql does
    /// exactly that. FirebirdClient refuses the execute until they are declared.
    /// </summary>
    public static IReadOnlyList<string> ColonMarkers(string text)
    {
        var markers = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        var n = text.Length;
        while (i < n)
        {
            var ch = text[i];
            if (ch == '-' && text.AsSpan(i).StartsWith("--", StringComparison.Ordinal))
            {
                i = LineEnd(text, i);
            }
            else if (ch == '/' && text.AsSpan(i).StartsWith("/*", StringComparison.Ordinal))
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? n : end + 2;
            }
            else if (ch == '\'')
            {
                var end = StringEnd(text, i);
                if (end < 0)
                {
                    return markers;
                }
                i = end;
            }
            else if (ch == '"')
            {
                var end = QuotedEnd(text, i);
                if (end < 0)
                {
                    return markers;
                }
                i = end;
            }
            else if (ch == ':' && i + 1 < n && IdentStartSet.Contains(text[i + 1]))
            {
                var end = WordEnd(text, i + 1);
                var word = text[(i + 1)..end];
                if (!seen.Contains(word))
                {
                    seen.Add(word);
                    markers.Add(word);
                }
                i = end;
            }
            else
            {
                i++;
            }
        }
        return markers;
    }

    /// <summary>
    /// Replaces every named <c>:variable</c> marker outside string literals and comments with a
    /// positional <c>?</c>, returning the new text and the number of replacements. The engine
    /// returns the markers as named input parameters when a CREATE PROCEDURE is prepared through
    /// the API and expects the client to supply (ignored) values for them — isql does exactly that,
    /// and FirebirdClient binds positional parameters without demanding declarations.
    /// </summary>
    public static (string Text, int Markers) ReplaceColonMarkers(string text)
    {
        var sb = new StringBuilder(text.Length);
        var markers = 0;
        var i = 0;
        var n = text.Length;
        while (i < n)
        {
            var ch = text[i];
            if (ch == '-' && text.AsSpan(i).StartsWith("--", StringComparison.Ordinal))
            {
                var end = LineEnd(text, i);
                sb.Append(text[i..end]);
                i = end;
            }
            else if (ch == '/' && text.AsSpan(i).StartsWith("/*", StringComparison.Ordinal))
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? n : end + 2;
                sb.Append(text[i..end]);
                i = end;
            }
            else if (ch == '\'')
            {
                var end = StringEnd(text, i);
                if (end < 0)
                {
                    sb.Append(text[i..]);
                    break;
                }
                sb.Append(text[i..end]);
                i = end;
            }
            else if (ch == '"')
            {
                var end = QuotedEnd(text, i);
                if (end < 0)
                {
                    sb.Append(text[i..]);
                    break;
                }
                sb.Append(text[i..end]);
                i = end;
            }
            else if (ch == ':' && i + 1 < n && IdentStartSet.Contains(text[i + 1]))
            {
                var end = WordEnd(text, i + 1);
                sb.Append('?');
                markers++;
                i = end;
            }
            else
            {
                sb.Append(ch);
                i++;
            }
        }
        return (sb.ToString(), markers);
    }

    static int LineEnd(string text, int i)
    {
        var end = text.IndexOf('\n', i);
        return end < 0 ? text.Length : end;
    }

    static int WordEnd(string text, int i)
    {
        var n = text.Length;
        while (i < n && IdentSet.Contains(text[i]))
        {
            i++;
        }
        return i;
    }

    /// <summary>Index just past a <c>'…'</c> literal starting at <paramref name="i"/>; <c>''</c> is an escaped quote.</summary>
    static int StringEnd(string text, int i)
    {
        var n = text.Length;
        i++;
        while (i < n)
        {
            if (text[i] == '\'')
            {
                if (i + 1 < n && text[i + 1] == '\'')
                {
                    i += 2;
                    continue;
                }
                return i + 1;
            }
            i++;
        }
        return -1;
    }

    /// <summary>Index just past a <c>"…"</c> identifier; <c>""</c> is an escaped quote.</summary>
    static int QuotedEnd(string text, int i)
    {
        var n = text.Length;
        i++;
        while (i < n)
        {
            if (text[i] == '"')
            {
                if (i + 1 < n && text[i + 1] == '"')
                {
                    i += 2;
                    continue;
                }
                return i + 1;
            }
            i++;
        }
        return -1;
    }

    /// <summary>Index just past <c>q'X…X'</c> whose opening quote is at <paramref name="i"/>.</summary>
    static int AltStringEnd(string text, int i)
    {
        var n = text.Length;
        if (i + 1 >= n)
        {
            return -1;
        }
        var delim = text[i + 1];
        var closer = AltClosers.GetValueOrDefault(delim, delim);
        var end = text.IndexOf(string.Concat(closer, "'"), i + 2, StringComparison.Ordinal);
        return end < 0 ? -1 : end + 2;
    }

    /// <summary>True if a depth-0 <c>AS</c> in this head starts a PSQL body. A peek: six words.</summary>
    static bool PsqlHead(string head)
    {
        var words = IterTokens(head, limit: 6).Where(t => !t.Quoted).Select(t => t.Word).ToList();
        if (words.Count == 0 || !PsqlVerbs.Contains(words[0]))
        {
            return false;
        }
        if (words[0] == "EXECUTE")
        {
            return words.Count > 1 && words[1] == "BLOCK";
        }
        var rest = words.Skip(1).Where(w => w is not ("OR" or "ALTER")).ToList();
        return rest.Count > 0 && PsqlObjects.Contains(rest[0]);
    }

    /// <summary>True if the statement's last word is <c>END</c> (the PSQL recovery check). A finder: no limit.</summary>
    static bool EndsInEnd(string text)
    {
        var words = IterTokens(text, limit: null).Where(t => !t.Quoted).Select(t => t.Word).ToList();
        return words.Count > 0 && words[^1] == "END";
    }

    /// <summary>
    /// Leading <c>--</c> lines, then the statement, then the line the statement starts on. fb-dump writes
    /// a comment as an item of its own with no terminator, so a chunk between two terminators can begin
    /// with several of them — and the statement after them can be anything, SET TERM included.
    /// </summary>
    static (List<(int At, string Text)> Comments, string Body, int Offset) Peel(string raw)
    {
        var lines = raw.Split('\n');
        var comments = new List<(int At, string Text)>();
        var k = 0;
        while (k < lines.Length)
        {
            var stripped = lines[k].Trim();
            if (stripped.Length == 0)
            {
                k++;
                continue;
            }
            if (!stripped.StartsWith("--", StringComparison.Ordinal))
            {
                break;
            }
            comments.Add((k, stripped));
            k++;
        }
        while (k < lines.Length && lines[k].Trim().Length == 0)
        {
            k++;
        }
        return (comments, string.Join('\n', lines[k..]).Trim(), k);
    }

    /// <summary>The terminator <c>SET TERM x</c> asks for, or null if this is not that statement.</summary>
    static string? NewTerminator(string raw)
    {
        var stripped = Peel(raw).Body;
        var words = stripped.Split((char[])null!, 3, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 3
            || !words[0].Equals("SET", StringComparison.OrdinalIgnoreCase)
            || !words[1].Equals("TERM", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var first = words[2].Split((char[])null!, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is null ? null : first[..Math.Min(8, first.Length)];
    }

    static Statement Reindex(Statement stmt, int index) =>
        new(stmt.Text, stmt.Psql, new Origin(stmt.Origin.Source, stmt.Origin.Line, index), stmt.Kind, stmt.Recovered);

    /// <summary>
    /// One chunk between terminators: its leading <c>--</c> lines, then the statement. Keeping the
    /// comments separate is what lets <c>--plan</c> print them back verbatim and lets the classifier
    /// read the character-set line.
    /// </summary>
    static List<Statement> StatementsFor(string raw, string source, int line, bool psql, bool recovered, bool commentsOnly)
    {
        var (comments, body, offset) = Peel(raw);
        var outList = comments.Select(c => new Statement(c.Text, false, new Origin(source, line + c.At), Kind.Comment)).ToList();
        if (body.Length > 0 && !commentsOnly)
        {
            outList.Add(new Statement(body, psql, new Origin(source, line + offset), Kind.Sql, recovered));
        }
        return outList;
    }

    static string Normalise(string text) => text.Replace("\r\n", "\n").Replace("\r", "\n");

    static int[] Lines(string text)
    {
        var starts = new List<int> { 0 };
        var pos = text.IndexOf('\n');
        while (pos >= 0)
        {
            starts.Add(pos + 1);
            pos = text.IndexOf('\n', pos + 1);
        }
        return [.. starts];
    }
}
