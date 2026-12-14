using System.Text;

namespace FirebirdRestoreSchema.Tests;

public class ConfigTests
{
    [Fact]
    public void Flags_beat_the_environment()
    {
        var settings = Config.Resolve(_ => "env-db.fdb", database: "flag-db.fdb");

        Assert.Equal("flag-db.fdb", settings.Database);
    }

    [Fact]
    public void No_database_refuses_and_names_the_variable()
    {
        var ex = Assert.Throws<ConfigException>(() => Config.Resolve(_ => null));

        Assert.Contains("FB_DATABASE", ex.Message);
    }

    [Fact]
    public void A_whitespace_database_refuses_like_a_missing_one()
    {
        Assert.Throws<ConfigException>(() => Config.Resolve(_ => null, database: "   "));
    }

    [Fact]
    public void The_password_never_comes_from_the_command_line()
    {
        var settings = Config.Resolve(
            name => name == Config.EnvPassword ? "secret" : null,
            database: "db.fdb", user: "_given_user");

        Assert.Equal("secret", settings.Password);
        Assert.Equal("_given_user", settings.User);
    }

    [Fact]
    public void The_environment_fills_what_the_flags_leave()
    {
        var settings = Config.Resolve(name => name switch
        {
            Config.EnvDatabase => "env.fdb",
            Config.EnvUser => "ENV_USER",
            Config.EnvRole => "ENV_ROLE",
            Config.EnvCharset => "win-1251",
            _ => null,
        });

        Assert.Equal("env.fdb", settings.Database);
        Assert.Equal("ENV_USER", settings.User);
        Assert.Equal("ENV_ROLE", settings.Role);
        Assert.Equal("WIN1251", settings.Charset);
    }

    [Fact]
    public void The_charset_is_normalised_the_firebird_way()
    {
        Assert.Equal("WIN1251", Config.NormCharset(" win-1251 "));
        Assert.Equal("UTF8", Config.NormCharset("utf8"));
        Assert.Equal(Config.DefaultCharset, Config.Resolve(_ => null, database: "d").Charset);
    }
}

public class PreflightTests
{
    private static Target Target(int dialect = 3, string charset = "UTF8", double engine = 5.0,
        int pageSize = 8192, bool? security = null, (string Kind, string Name)[]? objects = null) =>
        new(dialect, charset, engine, pageSize, security, objects);

    private static Plan Plan(int? dialect = null, string? charset = null) => new([], dialect, charset);

    private static string? FatalOf(List<Finding> findings) =>
        findings.FirstOrDefault(f => f.Fatal)?.Text;

    [Fact]
    public void The_target_line_is_always_reported()
    {
        var findings = Preflight.Inspect(Plan(), Target());

        var info = findings.Single(f => f.Text.StartsWith("Target:"));
        Assert.Contains("Firebird 5", info.Text);
        Assert.Contains("dialect 3", info.Text);
        Assert.Contains("default charset UTF8", info.Text);
        Assert.Contains("page size 8192", info.Text);
    }

    [Fact]
    public void A_dialect_mismatch_down_is_fatal_and_force_downgrades_it()
    {
        var fatal = Preflight.Inspect(Plan(dialect: 3), Target(dialect: 1));
        Assert.NotNull(FatalOf(fatal));
        Assert.Contains("cannot hold it", FatalOf(fatal));

        var forced = Preflight.Inspect(Plan(dialect: 3), Target(dialect: 1), force: true);
        Assert.Null(FatalOf(forced));
        Assert.Contains("--force given", forced.Single(f => f.Text.Contains("dialect 3")).Text);
    }

    [Fact]
    public void A_dialect_mismatch_up_is_only_a_warning()
    {
        var findings = Preflight.Inspect(Plan(dialect: 1), Target(dialect: 3));

        Assert.Null(FatalOf(findings));
        Assert.Contains(findings, f => f.Text.Contains("the target is dialect 3"));
    }

    [Fact]
    public void A_charset_mismatch_is_only_ever_a_warning()
    {
        var findings = Preflight.Inspect(Plan(charset: "WIN1251"), Target(charset: "UTF8"));

        Assert.Null(FatalOf(findings));
        Assert.Contains(findings, f => f.Text.Contains("index key sizes change with it"));
    }

    [Fact]
    public void A_matching_charset_and_dialect_are_silent()
    {
        var findings = Preflight.Inspect(Plan(dialect: 3, charset: "utf8"), Target());

        Assert.DoesNotContain(findings, f => f.Level != Finding.Info && f.Text.Contains("dialect"));
        Assert.DoesNotContain(findings, f => f.Level != Finding.Info && f.Text.Contains("charset"));
    }

    [Fact]
    public void User_objects_are_fatal_and_force_downgrades()
    {
        var target = Target(objects: [("table", "OLD_T"), ("view", "OLD_V")]);

        var fatal = Preflight.Inspect(Plan(), target);
        Assert.Contains("the target already holds user objects: table OLD_T, view OLD_V", FatalOf(fatal));

        var forced = Preflight.Inspect(Plan(), target, force: true);
        Assert.Null(FatalOf(forced));
        Assert.Contains(forced, f => f.Text.Contains("--force given; objects that already exist"));
    }

    [Fact]
    public void An_empty_target_is_an_info_line()
    {
        var findings = Preflight.Inspect(Plan(), Target());

        Assert.Contains(findings, f => f.Text == "the target is empty");
    }

    [Fact]
    public void A_definer_default_warns_and_nothing_else_does()
    {
        // settled 2026-12-14 and pinned by the R0 spike: warn only when the target's default is
        // DEFINER; under INVOKER (or unknown, Firebird 3) nothing changes for clause-less objects.
        var definer = Preflight.Inspect(Plan(), Target(security: true));
        Assert.Contains(definer, f => f.Text.Contains("default SQL SECURITY is DEFINER"));

        foreach (var silent in new bool?[] { null, false })
        {
            var findings = Preflight.Inspect(Plan(), Target(security: silent));
            Assert.DoesNotContain(findings, f => f.Text.Contains("DEFINER"));
        }
    }
}

public class DbTests : IDisposable
{
    // the probe runs against the fake ADO connection, so the provider cast must not fire
    public DbTests() => Db.TransactionFactory = (_, _) => new FakeAdoTransaction();

    public void Dispose() =>
        Db.TransactionFactory = (connection, options) =>
            ((FirebirdSql.Data.FirebirdClient.FbConnection)connection).BeginTransaction(options);

    [Fact]
    public void The_connection_string_carries_the_dsn_and_stays_unpooled()
    {
        var settings = new Config.Settings("localhost/3050:db.fdb", "USER", "PASS", "ROLE", "UTF8");

        var cs = Db.ConnectionString(settings, dialect: 3);

        Assert.Contains("db.fdb", cs);
        Assert.Contains("UTF8", cs);
        Assert.Contains("Pooling=false", cs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dialect=3", cs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_applying_options_are_writable_no_wait()
    {
        var behavior = Db.WriteOptions().TransactionBehavior;

        Assert.True(behavior.HasFlag(FirebirdSql.Data.FirebirdClient.FbTransactionBehavior.NoWait));
        Assert.True(behavior.HasFlag(FirebirdSql.Data.FirebirdClient.FbTransactionBehavior.ReadCommitted));
        Assert.True(behavior.HasFlag(FirebirdSql.Data.FirebirdClient.FbTransactionBehavior.RecVersion));
        // The options carry no Read flag: without it the transaction stays writable, and without
        // NoWait the server's WAIT applies — the R0 spike proved both live.
        Assert.False(behavior.HasFlag(FirebirdSql.Data.FirebirdClient.FbTransactionBehavior.Read));
    }

    [Fact]
    public void The_catalog_options_are_read_only_no_wait()
    {
        var behavior = Db.ReadOptions().TransactionBehavior;

        Assert.True(behavior.HasFlag(FirebirdSql.Data.FirebirdClient.FbTransactionBehavior.Read));
        Assert.True(behavior.HasFlag(FirebirdSql.Data.FirebirdClient.FbTransactionBehavior.NoWait));
    }

    [Fact]
    public void The_engine_version_is_parsed_from_the_version_string()
    {
        Assert.Equal(5.0, Db.ParseEngine("WI-V5.0.3.1047"));
        Assert.Equal(4.0, Db.ParseEngine("WI-V4.0.1.1234 (64-bit)"));
        Assert.Equal(0, Db.ParseEngine(""));
        Assert.Equal(0, Db.ParseEngine("no version here"));
    }

    [Fact]
    public void Probe_assembles_the_target_from_the_catalog()
    {
        var connection = new FakeAdoConnection();
        connection.Results[Db.InfoSql] =
            [[3, 8192, "UTF8", "WI-V5.0.3.1047"]];
        connection.Results[Db.SqlSecuritySql] = [[true]];
        connection.Results[Db.ObjectsSql] =
            [
                ["table", "OLD_A"],
                ["table", "OLD_B"],
                ["view", "OLD_V"],
            ];
        connection.Results[Db.PackagesSql] = [["package", "OLD_PKG"]];

        var target = Db.Probe(connection);

        Assert.Equal(3, target.Dialect);
        Assert.Equal(8192, target.PageSize);
        Assert.Equal("UTF8", target.Charset);
        Assert.Equal(5.0, target.Engine);
        Assert.True(target.DefaultSqlSecurity);
        Assert.Equal([("table", "OLD_A"), ("table", "OLD_B"), ("view", "OLD_V"), ("package", "OLD_PKG")],
            target.Objects);
        Assert.False(target.Empty);
    }

    [Fact]
    public void Probe_refuses_an_engine_below_the_floor()
    {
        var connection = new FakeAdoConnection();
        connection.Results[Db.InfoSql] = [[1, 1024, "NONE", "WI-V2.6.1"]];
        connection.Results[Db.SqlSecuritySql] = [[null]];
        connection.Results[Db.ObjectsSql] = [];

        var ex = Assert.Throws<ConnectException>(() => Db.Probe(connection));

        Assert.Contains("needs 3.0 or newer", ex.Message);
    }

    [Fact]
    public void A_firebird3_target_has_no_default_sql_security_to_read()
    {
        var connection = new FakeAdoConnection();
        connection.Results[Db.InfoSql] = [[3, 4096, "NONE", "WI-V3.0.11"]];
        connection.Results[Db.SqlSecuritySql] = [[null]];
        connection.Results[Db.ObjectsSql] = [];

        var target = Db.Probe(connection);

        Assert.Null(target.DefaultSqlSecurity);
        Assert.True(target.Empty);
    }
}
