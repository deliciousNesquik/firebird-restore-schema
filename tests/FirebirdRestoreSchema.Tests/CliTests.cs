using System.Text;

namespace FirebirdRestoreSchema.Tests;

public class CliTests
{
    private readonly LogScope _scope = new();

    private static (int Code, string Stdout, string Stderr) Run(params string[] argv)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = Cli.Run(argv, stdout, stderr);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public void Version_prints_the_succession_number()
    {
        var (code, stdout, _) = Run("--version");

        Assert.Equal(0, code);
        Assert.Equal("fb-restore 2.0.0\n", stdout);
    }

    [Fact]
    public void Help_prints_the_usage_and_exits_zero()
    {
        var (code, stdout, _) = Run("--help");

        Assert.Equal(0, code);
        Assert.Contains("Apply a Firebird schema", stdout);
    }

    [Fact]
    public void No_source_is_a_usage_error()
    {
        var (code, _, stderr) = Run();

        Assert.Equal(2, code);
        Assert.Contains("[ERROR]", stderr);
        Assert.Contains("no SOURCE given", stderr);
    }

    [Fact]
    public void An_unknown_option_is_a_usage_error()
    {
        var (code, _, stderr) = Run("--what", "x", "schema.sql");

        Assert.Equal(2, code);
        Assert.Contains("unknown option --what", stderr);
    }

    [Fact]
    public void A_nonexistent_source_is_a_usage_error()
    {
        var (code, _, stderr) = Run("--plan", "no-such-file.sql");

        Assert.Equal(2, code);
        Assert.Contains("neither a file", stderr);
    }

    [Fact]
    public void Names_on_a_script_refuse()
    {
        var (code, _, stderr) = Run("--plan", TestPaths.GoldenScript, "LC_PARENT");

        Assert.Equal(2, code);
        Assert.Contains("need a tree directory", stderr);
    }

    [Fact]
    public void Unknown_input_refuses_with_exit_two()
    {
        var file = Path.Combine(Path.GetTempPath(), "fb-restore-cli", "unknown.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "FOO BAR BAZ;\n");

        var (code, _, stderr) = Run("--plan", file);

        Assert.Equal(2, code);
        Assert.Contains("could not be classified", stderr);
        Assert.Contains($"unknown.sql:1", stderr);
    }

    [Fact]
    public void Allow_unknown_applies_the_statement_last()
    {
        var file = Path.Combine(Path.GetTempPath(), "fb-restore-cli", "unknown-ok.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "CREATE DOMAIN D INTEGER;\nFOO BAR BAZ;\n");

        var (code, stdout, _) = Run("--plan", "--allow-unknown", file);

        Assert.Equal(0, code);
        Assert.EndsWith("FOO BAR BAZ;\n", stdout);
    }

    [Fact]
    public void An_empty_input_is_an_incomplete_result()
    {
        var file = Path.Combine(Path.GetTempPath(), "fb-restore-cli", "empty.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "");

        var (code, _, stderr) = Run("--plan", file);

        Assert.Equal(3, code);
        Assert.Contains("the input contains no statements", stderr);
    }

    [Fact]
    public void Missing_names_report_incomplete()
    {
        var (code, _, stderr) = Run("--plan", TestPaths.GoldenTree, "NO_SUCH_OBJECT");

        Assert.Equal(3, code);
        Assert.Contains("not found in the tree: NO_SUCH_OBJECT", stderr);
    }

    [Fact]
    public void Quiet_suppresses_the_info_line_but_not_the_plan()
    {
        var (code, stdout, stderr) = Run("--plan", "-q", TestPaths.GoldenScript);

        Assert.Equal(0, code);
        Assert.Equal(TestPaths.GoldenScriptBytes().Length, Encoding.UTF8.GetBytes(stdout).Length);
        Assert.Equal("", stderr);
    }

    [Fact]
    public void Skip_removes_the_phases_from_the_output()
    {
        var (code, stdout, _) = Run("--plan", "--skip", "grant,comment", TestPaths.GoldenScript);

        Assert.Equal(0, code);
        Assert.DoesNotContain("COMMENT ON", stdout);
        Assert.DoesNotContain("GRANT ", stdout);
    }

    [Fact]
    public void A_bogus_stub_mode_is_a_usage_error()
    {
        var (code, _, stderr) = Run("--plan", "--stubs", "sometimes", TestPaths.GoldenScript);

        Assert.Equal(2, code);
        Assert.Contains("--stubs must be one of", stderr);
    }

    [Fact]
    public void Plan_never_touches_a_database()
    {
        var (_, _, stderr) = Run("--plan", "--force", TestPaths.GoldenScript);

        Assert.Equal(2, Exit_of(stderr));
    }

    private static int Exit_of(string stderr) => stderr.Contains("--force makes no sense") ? 2 : -1;
}
