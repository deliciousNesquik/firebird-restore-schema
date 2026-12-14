using System.Globalization;
using System.Text;

namespace FirebirdRestoreSchema;

/// <summary>The parsed command line.</summary>
public sealed record Args(
    string? Source,
    IReadOnlyList<string> Names,
    string? Database,
    string? User,
    string? Role,
    string? Charset,
    bool Plan,
    bool Strict,
    bool Force,
    int RetryRounds,
    string? WriteFailed,
    int MaxErrors,
    string Stubs,
    bool AllowUnknown,
    string Skip,
    string Encoding,
    string? Type,
    bool WithDatabase,
    string? Verify,
    string FbDumpPath,
    bool Quiet,
    bool Verbose);

/// <summary>
/// Command line: argument parsing, mode selection, exit codes. Port of the Python predecessor's
/// <c>cli.py</c>, offline subset first. Two modes. <c>--plan</c> prints the apply order and never
/// opens a connection — the whole ordering half of the tool is provable without a database, and
/// nothing on that path touches the provider. Otherwise the plan is applied to the database given by
/// <c>-d</c>, which must already exist (the engine arrives with Phase R2–R3).
///
/// Exit codes: 0 everything applied; 1 infrastructure (cannot connect, a preflight objection, a
/// fatal engine error, input that exists but cannot be read); 2 usage error (arguments, or input the
/// restore refuses to order); 3 incomplete — statements were left unapplied.
/// </summary>
public static class Cli
{
    private const int ExitOk = 0;
    private const int ExitInfra = 1;
    private const int ExitUsage = 2;
    private const int ExitPartial = 3;

    private const string Usage =
        "Apply a Firebird schema from a tree of .sql files or one script.\n"
        + "\n"
        + "usage: fb-restore SOURCE [NAME ...] [options]\n"
        + "\n"
        + "  SOURCE                   fb-dump tree directory, script file, or - for stdin\n"
        + "  NAME ...                 object names to apply; none = everything in SOURCE (tree only)\n"
        + "  -d, --database DSN       target database: alias, path or HOST:ALIAS_OR_PATH\n"
        + "  -u, --user USER          user name; password only via env ISC_PASSWORD\n"
        + "  -r, --role ROLE          SQL role to connect with\n"
        + "  --charset CHARSET        connection character set\n"
        + "  --plan                   print the ordered script to stdout and exit; opens no connection\n"
        + "  --strict                 stop at the first statement that fails: no deferred retries\n"
        + "  --force                  continue past a preflight objection\n"
        + "  --retry-rounds N         retry rounds while failures keep shrinking [default 10]\n"
        + "  --write-failed FILE      write the statements that failed as a runnable script\n"
        + "  --max-errors N           how many failures to print in full [default 20]\n"
        + "  --stubs MODE             auto (a tree needs them, a script already has them), always, never\n"
        + "  --allow-unknown          apply unclassifiable statements last, instead of refusing\n"
        + "  --skip PHASE[,PHASE...]  leave whole phases out, e.g. --skip grant,comment\n"
        + "  --encoding ENC           how the input is decoded [default utf-8-sig]\n"
        + "  --type TYPE              restrict NAME to one category\n"
        + "  --verify SCRATCH_DSN     apply to a pre-existing empty scratch database, dump it with\n"
        + "                           the installed fb-dump, and byte-compare with the plan\n"
        + "  --fb-dump PATH           the fb-dump binary --verify runs [default: fb-dump]\n"
        + "  --with-database          with NAME given, also apply the database-level file\n"
        + "  -q, --quiet              errors only\n"
        + "  -v, --verbose            debug output\n"
        + "  --version                print the version\n"
        + "  -h, --help               this text\n"
        + "\n"
        + "The target database must already exist and should be empty; fb-restore never runs CREATE\n"
        + "DATABASE and never drops anything. Every transaction is read committed + record version,\n"
        + "NO WAIT. One transaction per phase: a phase is applied and committed as a unit, so a\n"
        + "failure leaves the phases before it committed. Diagnostics go to stderr; only --plan\n"
        + "writes to stdout.\n";

    /// <summary>Runs the command line: returns the process exit code.</summary>
    public static int Run(string[] argv, TextWriter stdout, TextWriter stderr)
    {
        Log.SetWriter(stderr);

        Args args;
        try
        {
            args = Parser.Parse(argv);
        }
        catch (UsageException ex)
        {
            if (ex.HelpRequested)
            {
                stdout.Write(Usage);
                return ExitOk;
            }
            if (ex.VersionRequested)
            {
                stdout.Write($"fb-restore {Meta.Version}\n");
                return ExitOk;
            }
            stderr.Write($"[ERROR] {ex.Message}\n");
            stderr.Write("try fb-restore --help\n");
            return ExitUsage;
        }

        Log.SetLevel(args.Quiet ? Level.Quiet : args.Verbose ? Level.Verbose : Level.Normal);

        Input found;
        try
        {
            found = SourceReader.Read(args.Source!);
        }
        catch (SourceException ex)
        {
            Log.Error(ex.Message);
            return ex.Message.Contains("neither a file") ? ExitUsage : ExitInfra;
        }
        foreach (var warning in found.Warnings)
        {
            Log.Warning(warning);
        }

        var (plan, buildCode) = BuildPlan(found, args);
        if (plan is null)
        {
            return buildCode;
        }

        if (plan.Statements.Count == 0)
        {
            Log.Error(args.Names.Count > 0 ? "nothing to apply" : "the input contains no statements");
            return ExitPartial;
        }

        if (args.Verify is { } scratch)
        {
            return RunVerify(args, plan, scratch);
        }

        if (!args.Plan)
        {
            return RunRestore(args, plan);
        }

        PlanBuilder.WritePlan(plan, stdout);
        var phases = plan.Statements.Select(p => p.Phase).OfType<Phase>().Distinct().Count();
        Log.Info($"{plan.Statements.Count} statement(s) in {phases} phase(s)");
        return plan.Missing.Count > 0 ? ExitPartial : ExitOk;
    }

    /// <summary>Connect, check, apply, report. Port of run_restore.</summary>
    private static int RunRestore(Args args, Plan plan)
    {
        Config.Settings settings;
        try
        {
            settings = Config.Resolve(n => Environment.GetEnvironmentVariable(n),
                database: args.Database, user: args.User, role: args.Role, charset: args.Charset);
        }
        catch (ConfigException ex)
        {
            Log.Error(ex.Message);
            return ExitUsage;
        }

        ISession? session = null;
        Outcome outcome;
        try
        {
            try
            {
                session = Db.SessionFactory(settings, plan.Dialect);
            }
            catch (ConnectException ex)
            {
                Log.Error(ex.Message);
                return ExitInfra;
            }

            var findings = Preflight.Inspect(plan, session.Target, force: args.Force);
            Report.Findings(findings);
            if (findings.Any(f => f.Fatal))
            {
                return ExitInfra;
            }

            var runnable = plan.Executable().ToList();
            var phases = runnable.Select(p => p.SortKey).Distinct().Count();
            Log.Info($"Applying {runnable.Count} statement(s) in {phases} phase(s)"
                     + (args.Strict ? " (strict)" : ""));
            var position = 0;
            var engine = new Engine(session.Tx,
                strict: args.Strict,
                retryRounds: args.RetryRounds,
                deferCap: Engine.DeferCap,
                onPhase: (phase, total, done, deferred) =>
                {
                    position++;
                    var name = phase is null ? "unclassified" : Model.PhaseName(phase);
                    var tail = deferred > 0 ? $", {deferred} deferred" : "";
                    Log.Info($"[{position}/{phases}] {name,-14} {done} of {total} applied{tail}");
                },
                onRound: Report.Rounds);
            outcome = engine.Apply(plan.Statements);
        }
        finally
        {
            session?.Dispose();
        }

        Report.Summarise(outcome, plan.Executable().Count());
        Report.PrintFailures(outcome, args.MaxErrors);
        if (args.WriteFailed is not null && outcome.Failures.Count > 0)
        {
            Report.WriteFailed(args.WriteFailed, outcome.Failures, args.Source!, settings.Database);
        }

        var runCode = outcome.Ok
            ? ExitOk
            : outcome.Fatal is { Verdict: Verdict.Fatal } ? ExitInfra : ExitPartial;
        // a partial selection is what was asked for, not an incomplete result — but missing names are
        return runCode == ExitOk && plan.Missing.Count > 0 ? ExitPartial : runCode;
    }

    /// <summary>
    /// The proof: apply to the pre-existing empty scratch the owner gave, dump the scratch with the
    /// installed fb-dump, and byte-compare with the plan. A failed apply is reported like a real
    /// run's failure (exit 3, no dump attempted); a difference in a documented shape is named and
    /// passes; anything else is an unexplained difference (exit 3).
    /// </summary>
    private static int RunVerify(Args args, Plan plan, string scratch)
    {
        Config.Settings settings;
        try
        {
            settings = Config.Resolve(n => Environment.GetEnvironmentVariable(n),
                database: scratch, user: args.User, role: args.Role, charset: args.Charset);
        }
        catch (ConfigException ex)
        {
            Log.Error(ex.Message);
            return ExitUsage;
        }

        ISession? session = null;
        Outcome outcome;
        try
        {
            try
            {
                session = Db.SessionFactory(settings, plan.Dialect);
            }
            catch (ConnectException ex)
            {
                Log.Error(ex.Message);
                return ExitInfra;
            }

            var findings = Preflight.Inspect(plan, session.Target, force: args.Force);
            Report.Findings(findings);
            if (findings.Any(f => f.Fatal))
            {
                return ExitInfra;
            }

            var runnable = plan.Executable().ToList();
            Log.Info($"Applying {runnable.Count} statement(s) to the scratch database"
                     + (args.Strict ? " (strict)" : ""));
            outcome = new Engine(session.Tx, strict: args.Strict, retryRounds: args.RetryRounds,
                deferCap: Engine.DeferCap).Apply(plan.Statements);
        }
        finally
        {
            session?.Dispose();
        }

        if (!outcome.Ok)
        {
            Report.Summarise(outcome, plan.Executable().Count());
            Report.PrintFailures(outcome, args.MaxErrors);
            Log.Error("verify: the scratch apply itself failed, so there is nothing to compare");
            return outcome.Fatal is { Verdict: Verdict.Fatal } ? ExitInfra : ExitPartial;
        }

        return Verify.Run(plan, settings, args.FbDumpPath);
    }

    private static (Plan? Plan, int Code) BuildPlan(Input found, Args args)
    {
        string? typeKey = null;
        if (args.Type is { } type)
        {
            try
            {
                typeKey = PlanBuilder.ResolveType(type);
            }
            catch (KeyNotFoundException)
            {
                Log.Error($"unknown --type {type}");
                return (null, ExitUsage);
            }
        }

        try
        {
            var plan = PlanBuilder.Build(found,
                stubs: args.Stubs,
                allowUnknown: args.AllowUnknown,
                skip: SkipSet(args.Skip),
                names: args.Names,
                typeKey: typeKey,
                withDatabase: args.WithDatabase);
            return (plan, ExitOk);
        }
        catch (PlanException ex)
        {
            Log.Error(ex.Message);
            return (null, ExitUsage);
        }
        catch (Exception ex)
        {
            // an unexpected failure is a report, not a crash
            Log.Error($"{ex.GetType().Name}: {ex.Message}");
            Log.Debug(ex.StackTrace ?? "");
            return (null, ExitInfra);
        }
    }

    private static IReadOnlySet<string> SkipSet(string raw) =>
        (IReadOnlySet<string>)raw.Split(',')
            .Select(part => part.Trim().ToLowerInvariant())
            .Where(part => part.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The arguments were wrong; the message says what.</summary>
    public sealed class UsageException(string message, bool helpRequested = false, bool versionRequested = false)
        : Exception(message)
    {
        public bool HelpRequested { get; } = helpRequested;
        public bool VersionRequested { get; } = versionRequested;
    }

    /// <summary>Hand-rolled parser: long options with = or space values, short options combined by space.</summary>
    public static class Parser
    {
        public static Args Parse(string[] argv)
        {
            string? source = null;
            var names = new List<string>();
            string? database = null;
            string? user = null;
            string? role = null;
            string? charset = null;
            bool plan = false;
            bool strict = false;
            bool force = false;
            bool allowUnknown = false;
            bool withDatabase = false;
            string? verify = null;
            var fbDumpPath = "fb-dump";
            bool quiet = false;
            bool verbose = false;
            var retryRounds = 10;
            string? writeFailed = null;
            var maxErrors = 20;
            var stubs = "auto";
            var skip = "";
            var encoding = "utf-8-sig";
            string? type = null;

            string Next(string option, int i)
            {
                if (i + 1 >= argv.Length)
                {
                    throw new UsageException($"{option} needs a value");
                }
                return argv[i + 1];
            }

            for (var i = 0; i < argv.Length; i++)
            {
                var arg = argv[i];
                if (arg.StartsWith("--", StringComparison.Ordinal))
                {
                    var (name, inline) = SplitInline(arg[2..]);
                    switch (name)
                    {
                        case "version":
                            throw new UsageException("", versionRequested: true);
                        case "help":
                            throw new UsageException("", helpRequested: true);
                        case "plan": plan = true; break;
                        case "strict": strict = true; break;
                        case "force": force = true; break;
                        case "allow-unknown": allowUnknown = true; break;
                        case "with-database": withDatabase = true; break;
                        case "verify": verify = inline ?? Next(arg, i++); break;
                        case "fb-dump": fbDumpPath = inline ?? Next(arg, i++); break;
                        case "database": database = inline ?? Next(arg, i++); break;
                        case "user": user = inline ?? Next(arg, i++); break;
                        case "role": role = inline ?? Next(arg, i++); break;
                        case "charset": charset = inline ?? Next(arg, i++); break;
                        case "write-failed": writeFailed = inline ?? Next(arg, i++); break;
                        case "skip": skip = inline ?? Next(arg, i++); break;
                        case "encoding": encoding = inline ?? Next(arg, i++); break;
                        case "type": type = inline ?? Next(arg, i++); break;
                        case "stubs":
                            stubs = (inline ?? Next(arg, i++)).ToLowerInvariant();
                            if (!PlanBuilder.StubModes.Contains(stubs))
                            {
                                throw new UsageException($"--stubs must be one of {string.Join(", ", PlanBuilder.StubModes)}");
                            }
                            break;
                        case "retry-rounds":
                            if (!int.TryParse(inline ?? Next(arg, i++), NumberStyles.Integer,
                                    CultureInfo.InvariantCulture, out retryRounds))
                            {
                                throw new UsageException("--retry-rounds must be a number");
                            }
                            break;
                        case "max-errors":
                            if (!int.TryParse(inline ?? Next(arg, i++), NumberStyles.Integer,
                                    CultureInfo.InvariantCulture, out maxErrors))
                            {
                                throw new UsageException("--max-errors must be a number");
                            }
                            break;
                        case "quiet":
                        case "verbose":
                            throw new UsageException($"--{name} is -q/-v, and they cannot be combined");
                        default:
                            throw new UsageException($"unknown option --{name}");
                    }
                    continue;
                }
                if (arg.StartsWith('-') && arg.Length > 1)
                {
                    switch (arg)
                    {
                        case "-h":
                            throw new UsageException("", helpRequested: true);
                        case "-q": quiet = true; break;
                        case "-v": verbose = true; break;
                        case "-d" or "-u" or "-r":
                        {
                            // Next(arg, i++) leaves i on the value; the loop's i++ moves past it.
                            var value = arg.Length > 2 ? arg[2..] : Next(arg, i++);
                            if (arg == "-d") database = value;
                            else if (arg == "-u") user = value;
                            else role = value;
                            break;
                        }
                        default:
                            throw new UsageException($"unknown option {arg}");
                    }
                    continue;
                }
                if (source is null)
                {
                    source = arg;
                }
                else
                {
                    names.Add(arg);
                }
            }

            if (quiet && verbose)
            {
                throw new UsageException("-q and -v cannot be combined");
            }
            if (encoding is not ("utf-8-sig" or "utf-8"))
            {
                throw new UsageException($"unsupported --encoding {encoding}; this build decodes utf-8-sig and utf-8");
            }
            if (retryRounds < 1)
            {
                throw new UsageException("--retry-rounds must be at least 1");
            }
            if (maxErrors < 0)
            {
                throw new UsageException("--max-errors cannot be negative");
            }
            if (source is null)
            {
                throw new UsageException("no SOURCE given: a fb-dump tree directory, a script file, or - for stdin");
            }

            // A script carries no object for its GRANT statements — the classifier can tell what kind
            // of statement it is, not whose it is — so selecting from one would silently leave the
            // selected objects without their rights.
            var selecting = names.Count > 0 || type is not null;
            if (selecting && !Directory.Exists(source))
            {
                throw new UsageException("NAME and --type need a tree directory: in a script, grants cannot be "
                                         + "attributed to the object they belong to");
            }
            if (withDatabase && !selecting)
            {
                throw new UsageException("--with-database only means something together with NAME");
            }
            if (plan)
            {
                if (strict) throw new UsageException("--strict makes no sense with --plan, which never touches a database");
                if (force) throw new UsageException("--force makes no sense with --plan, which never touches a database");
                if (writeFailed is not null) throw new UsageException("--write-failed makes no sense with --plan, which never touches a database");
                if (verify is not null) throw new UsageException("--verify makes no sense with --plan, which never touches a database");
            }
            if (verify is not null)
            {
                if (database is not null) throw new UsageException("--verify applies to the scratch database it is given; -d would apply to a different target");
                if (names.Count > 0 || type is not null) throw new UsageException("--verify proves the whole input; selection is for real targets");
            }
            if (writeFailed is not null && writeFailed != "-" && source != "-"
                && Path.GetFullPath(writeFailed) == Path.GetFullPath(source))
            {
                throw new UsageException("--write-failed would overwrite SOURCE");
            }

            return new Args(source, names, database, user, role, charset, plan, strict, force,
                retryRounds, writeFailed, maxErrors, stubs, allowUnknown, skip, encoding, type,
                withDatabase, verify, fbDumpPath, quiet, verbose);
        }

        private static (string Name, string? Inline) SplitInline(string text)
        {
            var eq = text.IndexOf('=');
            return eq < 0 ? (text, null) : (text[..eq], text[(eq + 1)..]);
        }
    }
}
