using System.Text;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;
using Tomlyn.Serialization;
using Tomlyn.Syntax;

namespace FirebirdRestoreSchema;

/// <summary>The input cannot be read or is not shaped like fb-dump output.</summary>
public sealed class SourceException(string message) : Exception(message);

/// <summary>One file of the input, read but not yet split.</summary>
public sealed record Source(
    string Name,         // path relative to the tree, or the file name, or "&lt;stdin&gt;"
    string Text,
    string Category = "",      // from the manifest; "" when unknown
    bool Database = false);    // the tree's database-level file

/// <summary>The whole input: the files, whether they came from a tree, and the warnings.</summary>
public sealed class Input
{
    public List<Source> Sources { get; } = [];
    public bool Tree { get; init; }
    public List<string> Warnings { get; } = [];
}

/// <summary>
/// The parts of <c>.fb-dump.toml</c> a consumer needs.
/// </summary>
public sealed record Manifest(IReadOnlyDictionary<string, string> Dirs, string Database)
{
    /// <summary>
    /// Which category a file in the tree belongs to, by its directory. Empty when the directory
    /// belongs to more than one category — nothing in the format forbids that, and the flat preset
    /// does exactly it. The manifest is deliberately *not* trusted for object names: fb-dump puts
    /// every name through SafeComponent, which replaces characters a file system rejects, so a file
    /// name is a hint and the DDL inside is the truth.
    /// </summary>
    public string CategoryOf(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        var directory = slash < 0 ? "" : relativePath[..slash];
        var matches = Dirs.Where(kv => kv.Value == directory).Select(kv => kv.Key).ToList();
        return matches.Count == 1 ? matches[0] : "";
    }
}

/// <summary>
/// Where the statements come from: a tree, a script file, or stdin. Port of the Python predecessor's
/// <c>fb_restore/source.py</c>. A tree written by fb-dump carries <c>.fb-dump.toml</c> — its layout;
/// the restore reads only what it needs from it (which directory holds which category, what the
/// database-level file is called), because that is what turns a directory of files back into the
/// order fb-dump would have written as one script.
/// </summary>
public static class SourceReader
{
    public const string ManifestName = ".fb-dump.toml";
    public const int LayoutVersion = 1;
    public const string Stdin = "-";

    // BOM-tolerant and strict: undecodable bytes refuse the input instead of quietly becoming
    // replacement characters.
    private static readonly Encoding SourceEncoding =
        Encoding.GetEncoding("utf-8", new EncoderExceptionFallback(), new DecoderExceptionFallback());

    private static readonly HashSet<char> UnsafeChars = ['/', '\\', ':', '*', '?', '"', '<', '>'];
    private static readonly HashSet<string> ReservedStems = new(StringComparer.Ordinal)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// What fb-dump makes of an object name when it becomes a file name. Verbatim copy of the dump's
    /// SafeComponent (the Python predecessor carries the same copy), because matching a requested
    /// name against a file name has to go through exactly the same transformation. It is lossy —
    /// A/B and A_B land on the same file — which is why a match is only ever a candidate until the
    /// DDL confirms it.
    /// </summary>
    public static string SafeComponent(string name)
    {
        var stripped = name.Trim();
        var sb = new StringBuilder(stripped.Length);
        foreach (var ch in stripped)
        {
            sb.Append(UnsafeChars.Contains(ch) || ch < ' ' ? '_' : ch);
        }
        var safe = sb.ToString().TrimEnd('.', ' ');
        if (safe.Length == 0)
        {
            return "_";
        }
        var stemEnd = safe.IndexOf('.');
        var stem = stemEnd < 0 ? safe : safe[..stemEnd];
        if (ReservedStems.Contains(stem.ToUpperInvariant()))
        {
            safe += "_";
        }
        return safe;
    }

    /// <summary>Read a tree directory, a script file, or stdin (<c>-</c>).</summary>
    public static Input Read(string spec)
    {
        if (spec == Stdin)
        {
            return new Input { Sources = { new Source("<stdin>", StripBom(Console.In.ReadToEnd())) } };
        }
        var path = Path.GetFullPath(spec);
        if (Directory.Exists(path))
        {
            return ReadTree(path);
        }
        if (File.Exists(path))
        {
            return new Input { Sources = { new Source(Path.GetFileName(path), ReadText(path)) } };
        }
        throw new SourceException($"{spec} is neither a file, a directory, nor - for stdin");
    }

    /// <summary>The tree's layout, or null when there is no manifest.</summary>
    public static Manifest? LoadManifest(string treeDir)
    {
        var marker = Path.Combine(treeDir, ManifestName);
        if (!File.Exists(marker))
        {
            return null;
        }
        var text = ReadText(marker);
        TomlTable table;
        try
        {
            var syntax = SyntaxParser.Parse(text, sourceName: null, validate: true);
            if (syntax.HasErrors)
            {
                var error = syntax.Diagnostics.First(d => d.Kind == DiagnosticMessageKind.Error);
                throw new SourceException($"{marker}: {error.Message.Trim()}");
            }
            table = TomlSerializer.Deserialize<TomlTable>(text, SourceTomlContext.Default.TomlTable)
                ?? throw new SourceException($"{marker}: the document is not a table");
        }
        catch (SourceException)
        {
            throw;
        }
        catch (ArgumentOutOfRangeException)
        {
            // The lexer reads the digits of a "\u" escape — or the character after a backslash —
            // without checking that the text still has them, and throws this instead of reporting a
            // diagnostic when the end of the text cuts the escape off (the dump's recorded finding).
            throw new SourceException($"{marker}: unterminated string or escape sequence");
        }
        catch (Exception ex)
        {
            throw new SourceException($"{marker}: {ex.Message}");
        }

        if (table.TryGetValue("version", out var versionValue))
        {
            var versionText = versionValue?.ToString() ?? "";
            if (!long.TryParse(versionText, out var version) || version != LayoutVersion)
            {
                throw new SourceException(
                    $"{marker}: layout version {versionText} is not supported by this fb-restore (expected {LayoutVersion})");
            }
        }

        var dirs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (table.TryGetValue("dirs", out var dirsValue))
        {
            if (dirsValue is not TomlTable dirsTable)
            {
                throw new SourceException($"{marker}: [dirs] must map known categories to directories");
            }
            foreach (var (key, value) in dirsTable)
            {
                if (!Model.CategoryKeys.Contains(key))
                {
                    throw new SourceException($"{marker}: [dirs] must map known categories to directories");
                }
                dirs[key] = value?.ToString() ?? "";
            }
        }

        var database = "DATABASE.sql";
        if (table.TryGetValue("database", out var databaseValue))
        {
            if (databaseValue is not string specified || specified.Length == 0)
            {
                throw new SourceException($"{marker}: database must be a file name");
            }
            database = specified;
        }
        return new Manifest(dirs, database);
    }

    private static Input ReadTree(string treeDir)
    {
        var manifest = LoadManifest(treeDir);
        var result = new Input { Tree = true };
        if (manifest is null)
        {
            result.Warnings.Add($"{treeDir} has no {ManifestName}: reading every .sql file and taking "
                                + "each object's category from its DDL");
        }

        var names = Directory
            .EnumerateFiles(treeDir, "*.sql", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(treeDir, path).Replace('\\', '/'))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        if (names.Count == 0)
        {
            throw new SourceException($"{treeDir} contains no .sql files");
        }
        foreach (var name in names)
        {
            var category = manifest?.CategoryOf(name) ?? "";
            var database = manifest is not null && name == manifest.Database;
            result.Sources.Add(new Source(name, ReadText(Path.Combine(treeDir, name)), category, database));
        }

        if (manifest is not null)
        {
            var known = manifest.Dirs.Values.ToHashSet(StringComparer.Ordinal);
            var unclaimed = result.Sources
                .Where(s => !s.Database && !known.Contains(DirectoryOf(s.Name)))
                .Select(s => s.Name)
                .ToList();
            if (unclaimed.Count > 0)
            {
                var shown = string.Join(", ", unclaimed.OrderBy(n => n, StringComparer.Ordinal).Take(3));
                result.Warnings.Add($"{unclaimed.Count} file(s) the layout does not account for will be "
                                    + $"applied last: {shown}{(unclaimed.Count > 3 ? "…" : "")}");
            }
        }
        return result;
    }

    private static string DirectoryOf(string name)
    {
        var slash = name.LastIndexOf('/');
        return slash < 0 ? "" : name[..slash];
    }

    private static string ReadText(string path)
    {
        try
        {
            // Reading with the strict encoding strips a byte-order mark and refuses undecodable bytes.
            return File.ReadAllText(path, SourceEncoding);
        }
        catch (DecoderFallbackException ex)
        {
            throw new SourceException($"{path}: cannot decode as UTF-8 ({ex.Message})");
        }
        catch (IOException ex)
        {
            throw new SourceException($"{path}: {ex.Message}");
        }
    }

    private static string StripBom(string text) => text.TrimStart('\uFEFF');
}

/// <summary>
/// The metadata for reading a manifest into a <see cref="TomlTable"/> — generated at compile time from
/// the attribute, so that nothing in the reader depends on reflection and it survives NativeAOT (the
/// dump's LayoutTomlContext pattern).
/// </summary>
[TomlSerializable(typeof(TomlTable))]
internal sealed partial class SourceTomlContext : TomlSerializerContext;
