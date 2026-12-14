using System.Text;

namespace FirebirdRestoreSchema.Tests;

/// <summary>
/// The verify roundtrip, offline: the apply through the fake session, the re-dump through the
/// injected dump runner. The scratch is the owner's pre-existing empty database; the re-dump comes
/// from the installed fb-dump binary (the runner seam stands in for it here).
/// </summary>
public class VerifyTests : IDisposable
{
    private readonly LogScope _scope = new();
    private readonly FakeAdoConnection _connection = new();
    private readonly FakeTx _tx = new();
    private readonly FakeTx Tx = new();
    private FakeSession? _session;
    private bool _dumpCalled;
    private string _dumpOutput = "";
    private Exception? _dumpThrows;

    public VerifyTests()
    {
        Verify.DumpRunner = (dsn, user, path) =>
        {
            _dumpCalled = true;
            if (_dumpThrows is not null)
            {
                throw _dumpThrows;
            }
            return _dumpOutput;
        };
    }

    void IDisposable.Dispose() =>
        Verify.DumpRunner = (dsn, user, path) => Verify.RunFbDump(dsn, user, path);

    private void UseTarget(Target target)
    {
        Db.SessionFactory = (_, _) =>
        {
            _session = new FakeSession(target, _connection, Tx);
            return _session;
        };
    }

    private int RunVerify(string script, string scratch = "localhost/3050:scratch.fdb")
    {
        var file = Path.Combine(Path.GetTempPath(), "fb-restore-tests",
            Guid.NewGuid().ToString("N"), "schema.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, script);
        return Cli.Run(["--verify", scratch, file], new StringWriter(),
            new StringWriter());
    }

    [Fact]
    public void A_matching_re_dump_passes()
    {
        UseTarget(EmptyTarget());
        _dumpOutput = "CREATE DOMAIN D INTEGER;\n";

        var code = RunVerify("CREATE DOMAIN D INTEGER;\n");

        Assert.Equal(0, code);
        Assert.True(_dumpCalled);
        Assert.True(Tx.Committed.Count > 0); // the scratch really received the schema
        var stderr = Log.Writer.ToString() ?? "";
        Assert.Contains("verify: the re-dump matches the plan byte for byte", stderr);
    }

    [Fact]
    public void An_unexplained_difference_fails_and_names_the_lines()
    {
        UseTarget(EmptyTarget());
        _dumpOutput = "CREATE DOMAIN D INTEGER;\nCREATE DOMAIN OTHER THING;\n";

        var code = RunVerify("CREATE DOMAIN D INTEGER;\n");

        Assert.Equal(3, code);
        var stderr = Log.Writer.ToString() ?? "";
        Assert.Contains("no documented shape explains it", stderr);
        Assert.Contains("first difference at line 2", stderr);
    }

    [Fact]
    public void A_view_reshaped_by_the_engine_is_a_documented_shape_and_passes()
    {
        UseTarget(EmptyTarget());
        // the re-dump spells the view's column list by the engine's ordinals: the documented shape
        _dumpOutput = "CREATE VIEW V (ONE) AS SELECT 1 FROM RDB$DATABASE;\n";

        var code = RunVerify("CREATE VIEW V AS SELECT 1 FROM RDB$DATABASE;\n");

        Assert.Equal(0, code);
        var stderr = Log.Writer.ToString() ?? "";
        Assert.Contains("a view re-dumped unequal", stderr);
        Assert.Contains("nothing is wrong on either side", stderr);
    }

    [Fact]
    public void A_missing_fb_dump_refuses_before_any_dump_happens()
    {
        UseTarget(EmptyTarget());
        _dumpThrows = new VerifyException(
            "fb-dump not found: --verify needs the fb-dump binary on PATH (or --fb-dump PATH)");

        var code = RunVerify("CREATE DOMAIN D INTEGER;\n");

        Assert.Equal(1, code);
        var stderr = Log.Writer.ToString() ?? "";
        Assert.Contains("fb-dump not found", stderr);
    }

    [Fact]
    public void A_failed_scratch_apply_reports_and_skips_the_dump()
    {
        UseTarget(EmptyTarget());
        Tx.OnExecute = sql => sql.Contains("A") ? new FakeError("deadlock", "40001") : null;
        _dumpOutput = "anything";

        var code = RunVerify("CREATE DOMAIN A INTEGER;\n");

        Assert.Equal(1, code); // a fatal apply failure is infrastructure
        Assert.False(_dumpCalled);
        var stderr = Log.Writer.ToString() ?? "";
        Assert.Contains("the scratch apply itself failed, so there is nothing to compare", stderr);
    }

    [Fact]
    public void A_preflight_objection_on_the_scratch_refuses()
    {
        UseTarget(new Target(3, "UTF8", 5.0, 8192, null, [("table", "OLD_T")]));

        var code = RunVerify("CREATE DOMAIN D INTEGER;\n");

        Assert.Equal(1, code);
        var stderr = Log.Writer.ToString() ?? "";
        Assert.Contains("already holds user objects", stderr);
    }

    [Fact]
    public void The_verify_arguments_have_their_own_rules()
    {
        var script = Script("CREATE DOMAIN D INTEGER;\n");

        // --verify is the scratch; -d would apply to a different target
        var withTarget = Cli.Run(["--verify", "scratch.fdb", "-d", "real.fdb", script],
            new StringWriter(), new StringWriter());
        Assert.Equal(2, withTarget);

        // --plan never touches a database, and --verify is all about the database
        var withPlan = Cli.Run(["--plan", "--verify", "scratch.fdb", script],
            new StringWriter(), new StringWriter());
        Assert.Equal(2, withPlan);

        // the proof is whole-input: selection is for real targets
        var withNames = Cli.Run(["--verify", "scratch.fdb", script, "SOME_OBJECT"],
            new StringWriter(), new StringWriter());
        Assert.Equal(2, withNames);
    }

    [Fact]
    public void The_diff_classifier_reads_the_documented_shape()
    {
        var plan = "CREATE VIEW V AS SELECT 1 FROM RDB$DATABASE;\n";
        var dump = "CREATE VIEW V (ONE) AS SELECT 1 FROM RDB$DATABASE;\n";

        var (known, report) = Verify.ClassifyDiff(plan, dump);

        Assert.True(known);
        Assert.Contains("a view re-dumped unequal", report);
        Assert.Contains("line 1", report);
    }

    [Fact]
    public void The_diff_classifier_reports_an_unknown_difference_honestly()
    {
        var (known, report) = Verify.ClassifyDiff(
            "CREATE DOMAIN D INTEGER;\n", "CREATE DOMAIN D INT;\n");

        Assert.False(known);
        Assert.Contains("no documented shape", report);
        Assert.Contains("plan:  CREATE DOMAIN D INTEGER;", report);
        Assert.Contains("dump:  CREATE DOMAIN D INT;", report);
    }

    private static string Script(string sql)
    {
        var file = Path.Combine(Path.GetTempPath(), "fb-restore-tests",
            Guid.NewGuid().ToString("N"), "schema.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, sql);
        return file;
    }

    private static Target EmptyTarget(int dialect = 3) => new(dialect, "UTF8", 5.0, 8192, null, []);

    private sealed class FakeSession(Target target, FakeAdoConnection connection, FakeTx tx) : ISession
    {
        public FakeTx Tx { get; } = tx;
        public Target Target { get; } = target;
        public bool Disposed { get; private set; }
        private readonly FakeAdoConnection _connection = connection;

        ITx ISession.Tx => Tx;

        public void Dispose()
        {
            Disposed = true;
            _ = _connection;
        }
    }
}
