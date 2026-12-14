namespace FirebirdRestoreSchema.Tests;

public class ScriptTests
{
    private static List<Statement> Sql(SplitResult result) =>
        result.Statements.Where(s => s.Kind == Kind.Sql).ToList();

    [Fact]
    public void Splits_on_the_default_terminator_and_carries_origins()
    {
        var result = Script.Split("-- top\nCREATE DOMAIN D INTEGER;\n", "schema.sql");

        Assert.Equal(2, result.Statements.Count);
        var comment = result.Statements[0];
        Assert.Equal(Kind.Comment, comment.Kind);
        Assert.Equal("-- top", comment.Text);
        Assert.Equal(1, comment.Origin.Line);
        Assert.Equal(0, comment.Origin.Index);
        var sql = result.Statements[1];
        Assert.Equal("CREATE DOMAIN D INTEGER", sql.Text);
        Assert.Equal(2, sql.Origin.Line);
        Assert.Equal(1, sql.Origin.Index);
        Assert.False(sql.Psql);
    }

    [Fact]
    public void A_semicolon_inside_a_string_literal_does_not_split()
    {
        var result = Script.Split("INSERT INTO T VALUES ('a;b');\n", "schema.sql");

        var sql = Assert.Single(Sql(result));
        Assert.Equal("INSERT INTO T VALUES ('a;b')", sql.Text);
    }

    [Fact]
    public void Semicolons_inside_comments_do_not_split()
    {
        // The terminator scan skips block and line comments; a terminator inside either is text.
        var result = Script.Split("INSERT INTO T VALUES (/* a;b */ 1, 'c;d');\n", "schema.sql");

        var sql = Assert.Single(Sql(result));
        Assert.Equal("INSERT INTO T VALUES (/* a;b */ 1, 'c;d')", sql.Text);
        // a leading "--" line still peels off as its own comment item
        Assert.Single(Sql(Script.Split("-- a;b\nCREATE DOMAIN D INTEGER;\n", "schema.sql")));
    }

    [Fact]
    public void Unterminated_string_refuses()
    {
        var ex = Assert.Throws<SplitException>(() => Script.Split("SELECT 'abc\n", "schema.sql"));

        Assert.Contains("unterminated string literal", ex.Message);
        Assert.Contains("schema.sql:1", ex.Message);
    }

    [Fact]
    public void Unterminated_block_comment_refuses()
    {
        var ex = Assert.Throws<SplitException>(() => Script.Split("/* abc", "schema.sql"));

        Assert.Contains("unterminated block comment", ex.Message);
    }

    [Fact]
    public void Unterminated_quoted_identifier_refuses()
    {
        var ex = Assert.Throws<SplitException>(() => Script.Split("SELECT \"abc\n", "schema.sql"));

        Assert.Contains("unterminated quoted identifier", ex.Message);
    }

    [Fact]
    public void Unterminated_alternative_literal_refuses()
    {
        var ex = Assert.Throws<SplitException>(() => Script.Split("SELECT q'{abc\n", "schema.sql"));

        Assert.Contains("unterminated alternative string literal", ex.Message);
    }

    [Fact]
    public void Set_term_roundtrip_yields_one_psql_statement_and_consumes_the_directives()
    {
        var result = Script.Split(
            "-- note\nSET TERM ^ ;\nCREATE PROCEDURE P AS BEGIN END\n^\nSET TERM ; ^\n", "schema.sql");

        var sql = Assert.Single(Sql(result));
        Assert.Equal("CREATE PROCEDURE P AS BEGIN END", sql.Text);
        Assert.True(sql.Psql);
        Assert.False(sql.Recovered);
        Assert.All(result.Statements, s => Assert.DoesNotContain("SET TERM", s.Text));
        // the comment written above the directive survives it
        Assert.Equal(Kind.Comment, result.Statements[0].Kind);
        Assert.Equal("-- note", result.Statements[0].Text);
    }

    [Fact]
    public void An_apostrophe_inside_an_alternative_literal_does_not_split()
    {
        var result = Script.Split("INSERT INTO T VALUES (q'{it's}', 2);\n", "schema.sql");

        var sql = Assert.Single(Sql(result));
        Assert.Equal("INSERT INTO T VALUES (q'{it's}', 2)", sql.Text);
    }

    [Fact]
    public void A_terminator_character_inside_an_alternative_literal_does_not_split()
    {
        var result = Script.Split("INSERT INTO T VALUES (q'{a;b}');\n", "schema.sql");

        var sql = Assert.Single(Sql(result));
        Assert.Equal("INSERT INTO T VALUES (q'{a;b}')", sql.Text);
    }

    [Fact]
    public void Psql_recovery_holds_a_set_term_less_body_together()
    {
        var result = Script.Split(
            "CREATE PROCEDURE P (A INT) AS\nBEGIN\n  x = 1;\n  y = 2;\nEND\n", "schema.sql");

        var sql = Assert.Single(Sql(result));
        Assert.True(sql.Psql);
        Assert.True(sql.Recovered);
        Assert.EndsWith("END", sql.Text);
        // at the tail the only warning is the missing terminator; the PSQL-body warning is the
        // terminator-branch's (pinned by the mid-file test below) — the predecessor's exact shape.
        Assert.Contains(result.Warnings, w => w.Contains("statement not terminated"));
    }

    [Fact]
    public void Psql_recovery_mid_file_yields_the_following_statements_untouched()
    {
        var result = Script.Split(
            "CREATE PROCEDURE P AS BEGIN x = 1; END;\nSELECT 2 FROM RDB$DATABASE;\n", "schema.sql");

        Assert.Equal(2, Sql(result).Count);
        Assert.True(Sql(result)[0].Recovered);
        Assert.True(Sql(result)[0].Psql);
        Assert.False(Sql(result)[1].Recovered);
        Assert.False(Sql(result)[1].Psql);
        Assert.Contains(result.Warnings, w => w.Contains("PSQL body read without a SET TERM block"));
    }

    [Fact]
    public void Psql_recovery_refuses_a_body_that_does_not_end_in_end()
    {
        var ex = Assert.Throws<SplitException>(
            () => Script.Split("CREATE PROCEDURE P AS BEGIN x = 1;\n", "schema.sql"));

        Assert.Contains("does not end in END", ex.Message);
        Assert.Contains("wrap it in SET TERM", ex.Message);
    }

    [Fact]
    public void The_finder_never_mistakes_a_peek_limit_a_30_parameter_procedure()
    {
        // 40 parameters put the body's AS far past token 64 — the 1.0.1 defect's shape. Written
        // without SET TERM, so the recovery holds it together; the head peek (6 words) must still
        // see CREATE PROCEDURE, and the END search must scan the whole statement.
        var parameters = string.Join(", ", Enumerable.Range(0, 40).Select(i => $"P{i:D2} INT"));
        var text = $"CREATE PROCEDURE P ({parameters}) AS BEGIN y = P00; END\n";

        var result = Script.Split(text, "schema.sql");

        var sql = Assert.Single(Sql(result));
        Assert.True(sql.Recovered);
        Assert.EndsWith("END", sql.Text);
        Assert.Contains(result.Warnings, w => w.Contains("statement not terminated"));
    }

    [Fact]
    public void Start_index_continues_the_numbering_across_files()
    {
        var result = Script.Split("-- c\nSELECT 1;", "second.sql", startIndex: 7);

        Assert.Equal(7, result.Statements[0].Origin.Index);
        Assert.Equal(8, result.Statements[1].Origin.Index);
        Assert.Equal("second.sql", result.Statements[1].Origin.Source);
    }

    [Fact]
    public void A_tail_without_terminator_warns()
    {
        var result = Script.Split("SELECT 1", "schema.sql");

        var sql = Assert.Single(Sql(result));
        Assert.Equal("SELECT 1", sql.Text);
        Assert.Contains(result.Warnings, w => w.Contains("statement not terminated"));
    }

    [Fact]
    public void Crlf_input_is_normalised()
    {
        var result = Script.Split("SELECT\r\n1;\r\n", "schema.sql");

        var sql = Assert.Single(Sql(result));
        Assert.DoesNotContain('\r', sql.Text);
        Assert.Equal("SELECT\n1", sql.Text);
    }

    [Fact]
    public void Iter_tokens_skips_literals_and_comments_and_reports_quoted_words()
    {
        var tokens = Script.IterTokens(
            "SELECT \"Quoted\" FROM /* c */ T WHERE S = 'a;b' AND X = q'{y;z}'").ToList();

        var words = tokens.Select(t => t.Quoted ? t.Word : t.Word).ToList();
        Assert.Equal(["SELECT", "Quoted", "FROM", "T", "WHERE", "S", "AND", "X"], words);
        Assert.False(tokens[0].Quoted);
        Assert.True(tokens[1].Quoted);
    }

    [Fact]
    public void Iter_tokens_limit_is_a_peek_not_a_search()
    {
        // limit counts tokens; the finder (limit: null) must reach the last word of a long head.
        var words = string.Join(" ", Enumerable.Range(0, 100).Select(i => $"W{i}"));
        var peeked = Script.IterTokens($"X {words} END", limit: 6).ToList();
        Assert.Equal(6, peeked.Count);
        var found = Script.IterTokens($"X {words} END", limit: null).ToList();
        Assert.Equal("END", found.Last().Word);
    }
}
