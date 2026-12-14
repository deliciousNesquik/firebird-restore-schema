namespace FirebirdRestoreSchema.Tests;

public class RenderTests
{
    [Fact]
    public void Non_psql_statement_gets_semicolon() =>
        Assert.Equal("CREATE DOMAIN D INTEGER;\n", Renderer.Render([("CREATE DOMAIN D INTEGER", false)]));

    [Fact]
    public void Consecutive_psql_shares_one_block() =>
        Assert.Equal(
            "SET TERM ^ ;\n\nCREATE PROCEDURE A\nAS\nBEGIN\nEND\n^\n\nCREATE PROCEDURE B\nAS\nBEGIN\nEND\n^\n\nSET TERM ; ^\n",
            Renderer.Render(
            [
                ("CREATE PROCEDURE A\nAS\nBEGIN\nEND", true),
                ("CREATE PROCEDURE B\nAS\nBEGIN\nEND", true),
            ]));

    [Fact]
    public void Terminator_falls_back_when_caret_appears_in_a_body()
    {
        var text = Renderer.Render([("CREATE PROCEDURE P\nAS\nBEGIN\n/* a ^ b */\nEND", true)]);

        Assert.Contains("SET TERM ~ ;", text);
        Assert.Contains("\n~\n", text);
    }

    [Fact]
    public void A_comment_line_closes_the_psql_block() =>
        Assert.Equal(
            "SET TERM ^ ;\n\nP\n^\n\nSET TERM ; ^\n\n-- note\n",
            Renderer.Render([("P", true), ("-- note", false)]));

    [Fact]
    public void A_trailing_line_comment_puts_semicolon_on_its_own_line() =>
        Assert.Equal("SELECT 1 -- note\n;\n", Renderer.Render([("SELECT 1 -- note", false)]));

    [Fact]
    public void The_terminator_the_catalog_left_is_stripped() =>
        Assert.Equal(
            "SET TERM ^ ;\n\nEND\n^\n\nSET TERM ; ^\n",
            Renderer.Render([("END^", true)]));

    [Fact]
    public void Empty_statements_are_skipped() => Assert.Equal("", Renderer.Render([("", false), ("   ", true)]));

    [Fact]
    public void Nothing_carries_a_carriage_return()
    {
        Assert.DoesNotContain('\r', Renderer.Render([("CREATE DOMAIN D INTEGER", false)]));
        Assert.DoesNotContain('\r', Renderer.Render([("P", true), ("-- note", false)]));
        Assert.DoesNotContain('\r', Renderer.Render([("SELECT 1 -- note", false)]));
    }
}
