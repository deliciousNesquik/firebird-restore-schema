using System.Text;

namespace FirebirdRestoreSchema.Tests;

/// <summary>
/// The full CLI path over the session seam: --plan provably opens no connection, the apply path
/// reports preflight, applies, and exits by the contract.
/// </summary>
public class CliEndToEndTests : IDisposable
{
    private readonly LogScope _scope = new();
    private readonly FakeAdoConnection _connection = new();
    private readonly FakeTx _tx = new();
    private FakeTx Tx => _tx;
    private FakeSession? _session;
    private Config.Settings? _capturedSettings;
    private int? _capturedDialect;
    private bool _factoryCalled;

    public void Dispose()
    {
        Db.SessionFactory = Db.Open; // restore the real session factory
    }

    private FakeSession Session => _session!;

    private void UseTarget(Target target)
    {
        Db.SessionFactory = (settings, dialect) =>
        {
            _factoryCalled = true;
            _capturedSettings = settings;
            _capturedDialect = dialect;
            _session = new FakeSession(target, _connection, _tx);
            return _session;
        };
    }

    private static (int Code, string Stdout, string Stderr) Run(params string[] argv)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = Cli.Run(argv, stdout, stderr);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private string Script(string sql)
    {
        var file = Path.Combine(Path.GetTempPath(), "fb-restore-tests",
            Guid.NewGuid().ToString("N"), "schema.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, sql);
        return file;
    }

    private static Target EmptyTarget(int dialect = 3) =>
        new(dialect, "UTF8", 5.0, 8192, null, []);

    [Fact]
    public void Plan_still_opens_no_connection()
    {
        var script = Script("CREATE DOMAIN D INTEGER;\n");

        var (code, stdout, _) = Run("--plan", script);

        Assert.Equal(0, code);
        Assert.Contains("CREATE DOMAIN D INTEGER;", stdout);
        Assert.False(_factoryCalled);
    }

    [Fact]
    public void An_apply_runs_end_to_end_and_closes_its_session()
    {
        UseTarget(EmptyTarget());
        var script = Script("CREATE DOMAIN D INTEGER;\n");

        var (code, _, stderr) = Run(script, "-d", "localhost/3050:target.fdb", "-u", "SYSDBA");
        Assert.True(code == 0, $"exit {code}\nstderr: {stderr}");
        Assert.True(_factoryCalled);
        Assert.Equal("localhost/3050:target.fdb", _capturedSettings!.Database);
        Assert.Equal("SYSDBA", _capturedSettings.User);
        Assert.Null(_capturedDialect); // no dialect in the input: the provider's default stands
        Assert.Equal(["CREATE DOMAIN D INTEGER"], Tx.Committed);
        Assert.True(Session.Disposed);
        Assert.Contains("Applying 1 statement(s) in 1 phase(s)", stderr);
        Assert.Contains("Done: 1/1 applied, 0 failed; 1 phase(s) committed", stderr);
    }

    [Fact]
    public void The_input_dialect_is_honoured_before_the_connection_is_made()
    {
        UseTarget(EmptyTarget());
        var script = Script("SET SQL DIALECT 1;\nCREATE DOMAIN D INTEGER;\n");

        var (_, _, _) = Run(script, "-d", "target.fdb");

        Assert.Equal(1, _capturedDialect);
    }

    [Fact]
    public void A_preflight_objection_refuses_before_any_write()
    {
        UseTarget(new Target(3, "UTF8", 5.0, 8192, null, [("table", "OLD_T")]));
        var script = Script("CREATE DOMAIN D INTEGER;\n");

        var (code, _, stderr) = Run(script, "-d", "target.fdb");

        Assert.Equal(1, code);
        Assert.Empty(Tx.Sent); // nothing was written
        Assert.Contains("the target already holds user objects: table OLD_T", stderr);
        Assert.True(Session.Disposed);
    }

    [Fact]
    public void Force_applies_anyway_with_a_warning()
    {
        UseTarget(new Target(3, "UTF8", 5.0, 8192, null, [("table", "OLD_T")]));
        var script = Script("CREATE DOMAIN D INTEGER;\n");

        var (code, _, stderr) = Run("--force", script, "-d", "target.fdb");

        Assert.Equal(0, code);
        Assert.Contains(Tx.Committed, s => s.Contains("CREATE DOMAIN D"));
        Assert.Contains("--force given; objects that already exist", stderr);
    }

    [Fact]
    public void An_engine_failure_is_an_incomplete_result_and_write_failed_carries_it()
    {
        UseTarget(EmptyTarget());
        var script = Script("CREATE DOMAIN D INTEGER;\nCREATE DOMAIN E INTEGER;\n");
        Tx.OnExecute = sql => sql == "CREATE DOMAIN E INTEGER"
            ? new FakeError("key size exceeds implementation restriction", "42000",
                gds: [Isc.Codes["isc_no_dup"]])
            : null;
        var writeFailed = Path.Combine(Path.GetTempPath(), "fb-restore-tests",
            Guid.NewGuid().ToString("N"), "failed.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(writeFailed)!);

        var (code, _, stderr) = Run(script, "-d", "target.fdb",
            "--write-failed", writeFailed, "--allow-unknown");

        Assert.Equal(3, code);
        Assert.Contains("Done: 1/2 applied", stderr);
        Assert.Contains("could not be applied", stderr);
        Assert.Contains("could not be applied", stderr);
        Assert.True(File.Exists(writeFailed));
        var text = File.ReadAllText(writeFailed);
        Assert.Contains("-- Statements fb-restore could not apply.", text);
        Assert.Contains("CREATE DOMAIN E INTEGER;", text);
    }

    [Fact]
    public void A_fatal_failure_is_infrastructure()
    {
        UseTarget(EmptyTarget());
        Tx.OnExecute = sql => sql.Contains("A") ? new FakeError("deadlock", "40001") : null;
        var script = Script("CREATE DOMAIN A INTEGER;\n");

        var (code, _, stderr) = Run(script, "-d", "target.fdb");

        Assert.Equal(1, code);
        Assert.Contains("failed and was rolled back", stderr);
        Assert.True(Session.Disposed);
    }

    [Fact]
    public void A_connection_failure_is_infrastructure()
    {
        Db.SessionFactory = (_, _) => throw new ConnectException("cannot connect to target.fdb: host not found");

        var script = Script("CREATE DOMAIN D INTEGER;\n");
        var (code, _, stderr) = Run(script, "-d", "target.fdb");

        Assert.Equal(1, code);
        Assert.Contains("cannot connect to target.fdb", stderr);
    }

    [Fact]
    public void A_missing_database_is_a_usage_error()
    {
        var script = Script("CREATE DOMAIN D INTEGER;\n");

        var (code, _, stderr) = Run(script);

        Assert.Equal(2, code);
        Assert.Contains("FB_DATABASE", stderr);
    }

    private sealed class FakeSession(Target target, FakeAdoConnection connection, FakeTx tx) : ISession
    {
        public FakeTx Tx { get; } = tx;
        public Target Target { get; } = target;
        public bool Disposed { get; private set; }

        ITx ISession.Tx => Tx;

        public void Dispose()
        {
            Disposed = true;
            _ = connection;
        }
    }
}
