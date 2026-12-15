namespace FirebirdRestoreSchema.Tests;

public class StubsTests
{
    private static Planned Planned(string text, Phase phase, string category) =>
        new(new Statement(text, false, new Origin("07_TABLES/P.sql", 5)), phase, category);

    [Fact]
    public void A_procedure_grows_a_header_stub()
    {
        var stub = Stubs.StubFor(Planned(
            "CREATE PROCEDURE P (A INT) AS BEGIN X = A; END", Phase.Routine, "procedure"));

        Assert.NotNull(stub);
        Assert.Equal("CREATE OR ALTER PROCEDURE P (A INT)\nAS\nBEGIN\nEND", stub.Text);
        Assert.True(stub.Psql);
        Assert.Equal(Kind.Sql, stub.Kind);
        // the stub keeps its statement's identity: same source, line and index
        Assert.Equal("07_TABLES/P.sql", stub.Origin.Source);
        Assert.Equal(5, stub.Origin.Line);
        Assert.Equal(0, stub.Origin.Index);
    }

    [Fact]
    public void The_stub_body_is_the_dumps_single_line_begin_end()
    {
        // A selectable procedure (SUSPEND in the real body) gets a selectable stub: views and
        // procedures selecting from it compile against the stub (the R5 gate's cascade lesson).
        var stub = Stubs.StubFor(Planned(
            "CREATE PROCEDURE P RETURNS (B INT) AS BEGIN SUSPEND; END", Phase.Routine, "procedure"));

        Assert.NotNull(stub);
        Assert.Equal("CREATE OR ALTER PROCEDURE P RETURNS (B INT)\nAS\nBEGIN\n  SUSPEND;\nEND", stub.Text);
    }

    [Fact]
    public void Deterministic_is_stripped_from_the_header()
    {
        var stub = Stubs.StubFor(Planned(
            "CREATE FUNCTION F (A INT) RETURNS INT DETERMINISTIC AS BEGIN END", Phase.Routine, "function"));

        Assert.NotNull(stub);
        Assert.StartsWith("CREATE OR ALTER FUNCTION F (A INT) RETURNS INT\nAS\nBEGIN\nEND", stub.Text);
        Assert.DoesNotContain("DETERMINISTIC", stub.Text);
    }

    [Theory]
    [InlineData("CREATE PROCEDURE P AS BEGIN END")]
    [InlineData("RECREATE PROCEDURE P AS BEGIN END")]
    [InlineData("ALTER PROCEDURE P AS BEGIN END")]
    [InlineData("CREATE OR ALTER PROCEDURE P AS BEGIN END")]
    public void Every_verb_rewrites_to_create_or_alter(string sql)
    {
        var stub = Stubs.StubFor(Planned(sql, Phase.Routine, "procedure"));

        Assert.NotNull(stub);
        Assert.StartsWith("CREATE OR ALTER PROCEDURE P\nAS\nBEGIN\nEND", stub.Text);
    }

    [Fact]
    public void The_30_parameter_procedure_stubs_correctly_a_finder_not_a_peek()
    {
        var parameters = string.Join(", ", Enumerable.Range(0, 40).Select(i => $"P{i:D2} INT"));
        var text = $"CREATE PROCEDURE P ({parameters}) AS BEGIN Y = P00; END";

        var stub = Stubs.StubFor(Planned(text, Phase.Routine, "procedure"));

        Assert.NotNull(stub);
        // the cut happened at the real AS, past every one of the 40 parameters
        Assert.Contains("P39 INT)\nAS\nBEGIN\nEND", stub.Text);
        Assert.StartsWith("CREATE OR ALTER PROCEDURE P", stub.Text);
    }

    [Fact]
    public void A_quoted_as_is_never_the_cut()
    {
        var stub = Stubs.StubFor(Planned(
            "CREATE PROCEDURE P (\"AS\" INT) AS BEGIN END", Phase.Routine, "procedure"));

        Assert.NotNull(stub);
        Assert.Equal("CREATE OR ALTER PROCEDURE P (\"AS\" INT)\nAS\nBEGIN\nEND", stub.Text);
    }

    [Theory]
    [InlineData("CREATE PACKAGE PK AS BEGIN END", Phase.RoutineStub, "package")]
    [InlineData("CREATE PROCEDURE P EXTERNAL NAME 'm!p' ENGINE UDR", Phase.RoutineStub, "procedure")]
    [InlineData("CREATE PROCEDURE P AS BEGIN END", Phase.RoutineStub, "procedure")]
    [InlineData("CREATE PROCEDURE P AS BEGIN END", Phase.Grant, "grant")]
    [InlineData("CREATE TABLE T (ID INT)", Phase.Table, "table")]
    public void Nothing_to_make_for_packages_external_routines_and_other_phases(
        string sql, Phase phase, string category)
    {
        Assert.Null(Stubs.StubFor(Planned(sql, phase, category)));
    }

    [Fact]
    public void A_headless_body_is_not_a_stub_deferred_retries_territory()
    {
        Assert.Null(Stubs.StubFor(Planned("CREATE PROCEDURE P (A INT)", Phase.Routine, "procedure")));
    }
}
