using System.Globalization;
using System.Runtime.CompilerServices;

namespace FirebirdRestoreSchema;

/// <summary>The input cannot be turned into an apply order.</summary>
public sealed class PlanException(string message) : Exception(message);

/// <summary>
/// Turn the input into an apply order. The whole point of the tool lives here: statements are
/// classified, routine stubs are inserted, and everything is sorted by <see cref="Phase"/> with a
/// stable sort — the same sort fb-dump's script writer does over the phases it assigned while
/// generating. Same input schema, same order out. Port of the Python predecessor's
/// <c>fb_restore/plan.py</c> with its <c>select.py</c> folded in.
///
/// A tree is walked in fb-dump's own order first (the database file, then the categories in
/// CategoryKeys order, objects by name), so that the order inside a phase matches too, not just the
/// phases themselves. **The builder is the only sort site**: the engine never sorts, or a planner
/// fault would surface only on a live database.
/// </summary>
public static class PlanBuilder
{
    /// <summary>The stub modes: synthesise what is missing, synthesise always, synthesise never.</summary>
    public static readonly string[] StubModes = ["auto", "always", "never"];

    private static readonly Dictionary<string, int> CategoryOrder =
        Model.CategoryKeys.Select((key, i) => (key, i)).ToDictionary(p => p.key, p => p.i, StringComparer.Ordinal);

    /// <summary>One source file after splitting: its statements and what it defines.</summary>
    private sealed class FileEntry(Source source)
    {
        public Source Source { get; } = source;
        public List<Planned> Items { get; set; } = [];

        /// <summary>
        /// fb-dump's walk order: the database file, then category, then object name. The name comes
        /// from the DDL, not the file name: SafeComponent mangles names on the way out, so the file
        /// name cannot be sorted on faithfully.
        /// </summary>
        public (int Group, int Rank, string Name, string File) Order
        {
            get
            {
                if (Source.Database)
                {
                    return (0, 0, "", Source.Name);
                }
                var category = Source.Category.Length > 0 ? Source.Category : DefinedKind();
                var rank = CategoryOrder.TryGetValue(category, out var value) ? value : Model.CategoryKeys.Length;
                return (1, rank, DefinedName(), Source.Name);
            }
        }

        private Planned? Defined() => Items.FirstOrDefault(p => p.Stmt.Kind == Kind.Sql && p.Name.Length > 0);

        public string DefinedKind() => Defined()?.Category ?? "";

        public string DefinedName() => Defined()?.Name ?? "";
    }

    /// <summary>
    /// Classify, order and complete the input. <paramref name="names"/>/<paramref name="typeKey"/>
    /// narrow it to the files those objects are defined in; <see cref="Plan.Missing"/> on the result
    /// names what was asked for and not found.
    /// </summary>
    public static Plan Build(Input input, string stubs = "auto", bool allowUnknown = false,
        IReadOnlyCollection<string>? skip = null, IReadOnlyList<string>? names = null,
        string? typeKey = null, bool withDatabase = false)
    {
        var files = input.Sources.Select(s => new FileEntry(s)).ToList();
        foreach (var entry in files)
        {
            SplitResult result;
            try
            {
                result = Script.Split(entry.Source.Text, entry.Source.Name);
            }
            catch (SplitException ex)
            {
                throw new PlanException(ex.Message);
            }
            foreach (var warning in result.Warnings)
            {
                Log.Warning(warning);
            }
            entry.Items = [.. result.Statements.Select(PlannedOf)];
        }

        if (input.Tree)
        {
            files = [.. files.OrderBy(f => f.Order)];
        }

        var missing = Array.Empty<string>();
        if (names is { Count: > 0 } || typeKey is not null)
        {
            (files, missing) = Narrow(files, names ?? [], typeKey, withDatabase);
        }

        var items = files.SelectMany(f => f.Items).ToList();
        Refuse(items, allowUnknown);

        items = RecoverStubs(items);
        var withStubs = AddStubs(items, stubs, tree: input.Tree);
        var skipSet = skip?.ToHashSet(StringComparer.Ordinal) ?? [];
        var kept = withStubs
            .Where(p => !skipSet.Contains(p.Category) && !skipSet.Contains(PhaseName(p.Phase)))
            .ToList();
        if (skipSet.Count > 0)
        {
            Log.Info($"{withStubs.Count - kept.Count} statement(s) skipped "
                     + $"({string.Join(", ", skipSet.OrderBy(s => s, StringComparer.Ordinal))})");
        }

        var ordered = Renumber(kept).OrderBy(p => p.SortKey).ToList(); // stable: input order inside a phase
        return new Plan(ordered, DialectOf(ordered), CharsetOf(ordered), missing);
    }

    /// <summary>A <c>--type</c> value as a category key.</summary>
    public static string ResolveType(string alias) =>
        Model.TypeAliases.TryGetValue(alias.Trim().ToLowerInvariant(), out var key)
            ? key
            : throw new KeyNotFoundException($"unknown --type {alias}");

    /// <summary>The plan as a runnable script — the same shape fb-dump writes.</summary>
    public static string RenderPlan(Plan plan) =>
        Renderer.Render(plan.Statements.Select(p => (p.Stmt.Text, p.Stmt.Psql)));

    /// <summary>
    /// Print the plan exactly as fb-dump prints its single script — the two outputs are byte-equal,
    /// trailing newline included (render already ends in one). The Python predecessor's print added a
    /// second trailing newline, putting its --plan one byte off the dump's script; the succession
    /// pins the dump's bytes.
    /// </summary>
    public static int WritePlan(Plan plan, TextWriter? stream = null)
    {
        (stream ?? Console.Out).Write(RenderPlan(plan));
        return plan.Statements.Count;
    }

    // ----- selection (the predecessor's select.py, folded in) -----

    /// <summary>Keep only the files the requested objects live in, in the tree's own order.</summary>
    private static (List<FileEntry> Kept, string[] Missing) Narrow(
        List<FileEntry> files, IReadOnlyList<string> names, string? typeKey, bool withDatabase)
    {
        var chosen = new HashSet<FileEntry>(ReferenceEqualityComparer.Instance);
        var missing = new List<string>();
        FileEntry? database = null;
        foreach (var entry in files)
        {
            if (entry.Source.Database)
            {
                database = entry;
            }
        }

        foreach (var requested in names)
        {
            var found = Match(files, requested, typeKey);
            if (found.Count == 0)
            {
                missing.Add(requested);
                continue;
            }
            var kinds = found.Select(f => f.Category).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
            if (kinds.Count > 1)
            {
                Log.Info($"'{requested}' matched several categories: {string.Join(", ", kinds)}");
            }
            foreach (var (entry, _, why) in found)
            {
                if (why == "file name")
                {
                    Log.Warning($"'{requested}' matched {entry.Source.Name} by file name; the object "
                                + $"there is '{DefinedName(entry)}'");
                }
                chosen.Add(entry);
            }
        }

        var kept = files.Where(chosen.Contains).ToList();
        if (database is not null)
        {
            if (!withDatabase)
            {
                var directives = database.Items.Where(i => !i.Executable).ToList();
                var dropped = database.Items.Count - directives.Count;
                if (dropped > 0)
                {
                    Log.Info($"{database.Source.Name}: {dropped} database-level statement(s) left out; "
                             + "pass --with-database to apply them too");
                }
                database = new FileEntry(database.Source) { Items = directives };
            }
            kept.Insert(0, database);
        }
        foreach (var name in missing)
        {
            Log.Warning($"not found in the tree: {name}");
        }
        if (names.Count > 0)
        {
            Log.Info("a selected object's references to objects outside the selection cannot be "
                     + "satisfied and will be reported as failures");
        }
        return (kept, [.. missing]);
    }

    /// <summary>
    /// Files that define <paramref name="requested"/>: (file, category, how it was matched). The file
    /// name is only ever a candidate — SafeComponent is lossy — and the DDL inside confirms it.
    /// </summary>
    private static List<(FileEntry Entry, string Category, string Why)> Match(
        List<FileEntry> files, string requested, string? typeKey)
    {
        var wanted = requested.Trim();
        var upper = wanted.ToUpperInvariant();
        var stem = SourceReader.SafeComponent(wanted);
        var found = new List<(FileEntry, string, string)>();
        foreach (var entry in files)
        {
            if (entry.Source.Database)
            {
                continue;
            }
            var matched = false;
            foreach (var item in entry.Items)
            {
                if (item.Stmt.Kind != Kind.Sql || item.Name.Length == 0)
                {
                    continue;
                }
                if (typeKey is not null && item.Category != typeKey)
                {
                    continue;
                }
                if (item.Name == wanted || item.Name.ToUpperInvariant() == upper)
                {
                    found.Add((entry, item.Category, "DDL"));
                    matched = true;
                    break;
                }
            }
            if (matched)
            {
                continue;
            }
            // No object of that name inside; the file name may still be the one a reader of the tree
            // would type, because SafeComponent mangled it.
            if (StemMatches(entry.Source.Name, stem) && TypeOk(entry, typeKey))
            {
                found.Add((entry, entry.Source.Category.Length > 0 ? entry.Source.Category : entry.DefinedKind(),
                    "file name"));
            }
        }
        return found;
    }

    private static bool StemMatches(string path, string stem)
    {
        var slash = path.LastIndexOf('/');
        var name = slash < 0 ? path : path[(slash + 1)..];
        var dot = name.IndexOf('.');
        var head = dot < 0 ? name : name[..dot];
        return head == stem || head.ToUpperInvariant() == stem.ToUpperInvariant();
    }

    private static bool TypeOk(FileEntry entry, string? typeKey) =>
        typeKey is null || (entry.Source.Category.Length > 0 ? entry.Source.Category : entry.DefinedKind()) == typeKey;

    private static string DefinedName(FileEntry entry) => entry.DefinedName();

    // ----- classification, refusals, stubs, ordering -----

    private static Planned PlannedOf(Statement stmt)
    {
        var found = Classifier.Classify(stmt);
        return new Planned(stmt, found.Phase, found.Category, found.Name,
            Executable: found.Executable && stmt.Kind == Kind.Sql);
    }

    /// <summary>
    /// Statements the restore will not order: forbidden ones always stop the run, unrecognised ones
    /// unless the caller takes responsibility for them.
    /// </summary>
    private static void Refuse(List<Planned> items, bool allowUnknown)
    {
        var forbidden = new List<string>();
        var unknown = new List<string>();
        foreach (var item in items)
        {
            var found = Classifier.Classify(item.Stmt);
            if (found.Verdict == "forbidden")
            {
                forbidden.Add($"{item.Stmt.Origin}: {found.Reason}");
            }
            else if (found.Verdict == "unknown")
            {
                unknown.Add($"{item.Stmt.Origin}: {Excerpt(item.Stmt.Text)} ({found.Reason})");
            }
            else if (found.Reason.Length > 0)
            {
                Log.Warning($"{item.Stmt.Origin}: {found.Reason}");
            }
        }
        if (forbidden.Count > 0)
        {
            throw new PlanException("the input contains statements fb-restore will not apply:\n  "
                                    + string.Join("\n  ", forbidden));
        }
        if (unknown.Count > 0 && !allowUnknown)
        {
            throw new PlanException($"{unknown.Count} statement(s) could not be classified; pass "
                                    + "--allow-unknown to apply them last anyway:\n  "
                                    + string.Join("\n  ", unknown.Take(10)));
        }
        foreach (var line in unknown)
        {
            Log.Warning($"applied last, not classified: {line}");
        }
    }

    private static string Excerpt(string text, int width = 60)
    {
        var flat = string.Join(" ", text.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= width ? flat : flat[..width] + "…";
    }

    /// <summary>
    /// Recognise the header fb-dump's script already contains. A script defines every PSQL routine
    /// twice — header first, then the body — and the two are ordinary CREATE OR ALTER statements,
    /// indistinguishable by shape. Position tells them apart: the first of the two is the header, and
    /// it belongs in the stub phase, which is where fb-dump had it.
    /// </summary>
    private static List<Planned> RecoverStubs(List<Planned> items)
    {
        var seen = new Dictionary<(string Kind, string Name), int>();
        for (var position = 0; position < items.Count; position++)
        {
            var item = items[position];
            if (item.Phase == Phase.Routine && item.Category is "procedure" or "function" && item.Name.Length > 0)
            {
                var key = (item.Category, item.Name.ToUpperInvariant());
                if (seen.TryGetValue(key, out var first))
                {
                    items[first] = items[first] with { Phase = Phase.RoutineStub };
                    seen.Remove(key);
                }
                else
                {
                    seen[key] = position;
                }
            }
        }
        return items;
    }

    /// <summary>Insert a header-only copy of every PSQL routine, at the routine's own position.</summary>
    private static List<Planned> AddStubs(List<Planned> items, string mode, bool tree)
    {
        if (mode == "never" || (mode == "auto" && !tree))
        {
            return items;
        }
        var have = items.Where(p => p.Phase == Phase.RoutineStub)
            .Select(p => (p.Category, p.Name.ToUpperInvariant()))
            .ToHashSet();
        var outList = new List<Planned>();
        var made = 0;
        foreach (var item in items)
        {
            if (!have.Contains((item.Category, item.Name.ToUpperInvariant())))
            {
                var stub = Stubs.StubFor(item);
                if (stub is not null)
                {
                    outList.Add(new Planned(stub, Phase.RoutineStub, item.Category, item.Name, Synthetic: true));
                    made++;
                }
                else if (item.Phase == Phase.Routine && item.Category is "procedure" or "function")
                {
                    Log.Warning($"{item.Stmt.Origin}: cannot find the body separator of "
                                + $"{(item.Name.Length > 0 ? item.Name : "a routine")}; no stub was made — "
                                + "if it calls a routine defined later, the deferred retries will pick it up");
                }
            }
            outList.Add(item);
        }
        if (made > 0)
        {
            Log.Debug($"{made} routine stub(s) synthesised");
        }
        return outList;
    }

    /// <summary>Give every statement its position in the whole input: failures report in that order.</summary>
    private static List<Planned> Renumber(List<Planned> items) =>
        items.Select((item, index) => item with
        {
            Stmt = item.Stmt with { Origin = item.Stmt.Origin with { Index = index } },
        }).ToList();

    /// <summary>The phase's name as the skip vocabulary spells it: lower case, underscores.</summary>
    private static string PhaseName(Phase? phase)
    {
        if (phase is null)
        {
            return "";
        }
        var name = phase.ToString()!;
        var sb = new System.Text.StringBuilder(name.Length + 4);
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

    private static int? DialectOf(List<Planned> items)
    {
        foreach (var item in items)
        {
            if (item.Category == "dialect" && item.Name.Length > 0 && item.Name.All(char.IsDigit))
            {
                return int.Parse(item.Name, CultureInfo.InvariantCulture);
            }
        }
        return null;
    }

    private static string? CharsetOf(List<Planned> items) =>
        items.FirstOrDefault(item => item.Category == "charset")?.Name;
}
