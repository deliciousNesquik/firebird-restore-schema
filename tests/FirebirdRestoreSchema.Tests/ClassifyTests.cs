namespace FirebirdRestoreSchema.Tests;

public class ClassifyTests
{
    public static readonly (string Sql, Phase Expected, string Category)[] Rows =
    [
        // every phase fb-dump can emit, with one statement that reaches it
        ("SET SQL DIALECT 3;", Phase.Dialect, "dialect"),                     // 0
        ("CREATE ROLE R;", Phase.Role, "role"),                               // 1
        ("CREATE COLLATION C FOR UTF8;", Phase.Collation, "collation"),       // 2
        ("ALTER CHARACTER SET WIN1251 SET DEFAULT COLLATION PXW_CYRL;", Phase.CharacterSet, "collation"), // 3
        ("DECLARE EXTERNAL FUNCTION F RETURNS CSTRING(10) ENTRY_POINT 'm' MODULE_NAME 'n';", Phase.Udf, "external_function"), // 4
        ("CREATE SEQUENCE G;", Phase.Generator, "generator"),                 // 5
        ("CREATE EXCEPTION E 'message';", Phase.Exception, "exception"),      // 6
        ("CREATE DOMAIN D INTEGER;", Phase.Domain, "domain"),                 // 7
        ("CREATE TABLE T (ID INTEGER);", Phase.Table, "table"),               // 8
        ("ALTER TABLE T ADD ID2 INTEGER;", Phase.TableAlter, "table"),        // 9
        ("ALTER TABLE T ADD CONSTRAINT PK_T PRIMARY KEY (ID);", Phase.Key, "table"), // 10
        ("CREATE PACKAGE PK AS BEGIN END;", Phase.RoutineStub, "package"),    // 11
        ("ALTER TABLE T ADD CONSTRAINT C_T CHECK (ID > 0);", Phase.Check, "table"), // 12
        ("ALTER TABLE T ADD CONSTRAINT FK_T FOREIGN KEY (ID) REFERENCES P (ID);", Phase.ForeignKey, "table"), // 13
        ("CREATE INDEX I ON T (ID);", Phase.Index, "index"),                  // 14
        ("ALTER INDEX I INACTIVE;", Phase.IndexState, "index"),               // 15
        ("CREATE VIEW V AS SELECT 1 FROM RDB$DATABASE;", Phase.View, "view"), // 16
        ("CREATE PROCEDURE P (A INT) AS BEGIN END;", Phase.Routine, "procedure"), // 17
        ("CREATE TRIGGER TR FOR T ACTIVE BEFORE INSERT AS BEGIN END;", Phase.Trigger, "trigger"), // 18
        ("CREATE TRIGGER TR ACTIVE ON CONNECT AS BEGIN END;", Phase.TriggerDdl, "trigger"), // 19
        ("COMMENT ON TABLE T IS 'x';", Phase.Comment, "table"),               // 20
        ("GRANT SELECT ON T TO U;", Phase.Grant, "grant"),                    // 21
    ];

    public static IEnumerable<object[]> Corpus() =>
        Rows.Select(r => new object[] { r.Sql, r.Expected, r.Category });

    [Theory]
    [MemberData(nameof(Corpus))]
    public void The_decision_table_reaches_every_phase(string sql, Phase expected, string category)
    {
        var statement = new Statement(sql[..^1], false, new Origin("schema.sql", 1));
        var classification = Classifier.Classify(statement);

        Assert.Equal(expected, classification.Phase);
        Assert.Equal(category, classification.Category);
        Assert.Equal("ok", classification.Verdict);
    }

    [Fact]
    public void The_corpus_reaches_all_twenty_two_phases() =>
        Assert.Equal(22, Rows.Select(r => r.Expected).Distinct().Count());

    [Fact]
    public void Head_only_a_create_inside_a_body_cannot_reclassify_its_statement()
    {
        var statement = new Statement(
            "CREATE PROCEDURE P AS BEGIN ALTER TABLE T ADD X INT; END", false, new Origin("f.sql", 1));

        var classification = Classifier.Classify(statement);

        Assert.Equal(Phase.Routine, classification.Phase);
        Assert.Equal("procedure", classification.Category);
    }

    [Fact]
    public void Quoted_words_never_match_keywords()
    {
        var statement = new Statement("CREATE TABLE \"PRIMARY\" (X INTEGER)", false, new Origin("f.sql", 1));

        var classification = Classifier.Classify(statement);

        Assert.Equal(Phase.Table, classification.Phase);
        Assert.Equal("PRIMARY", classification.Name);
    }

    [Theory]
    [InlineData("CREATE DATABASE 'x.fdb';", "never creates a database")]
    [InlineData("CREATE SCHEMA S;", "never creates a database")]
    [InlineData("DROP DATABASE;", "never drops anything")]
    [InlineData("DROP TABLE T;", "never drops anything")]
    [InlineData("CONNECT 'x.fdb';", "connects with -d")]
    public void Forbidden_statements_refuse_before_any_ordering(string sql, string reasonPart)
    {
        var statement = new Statement(sql[..^1], false, new Origin("f.sql", 1));

        var classification = Classifier.Classify(statement);

        Assert.Null(classification.Phase);
        Assert.Equal("forbidden", classification.Verdict);
        Assert.Contains(reasonPart, classification.Reason);
    }

    [Theory]
    [InlineData("INSERT INTO T VALUES (1);", "dml")]
    [InlineData("UPDATE T SET X = 1;", "dml")]
    [InlineData("DELETE FROM T;", "dml")]
    [InlineData("MERGE INTO T;", "dml")]
    [InlineData("EXECUTE BLOCK AS BEGIN END;", "dml")]
    public void Dml_is_recognized_explicitly_and_sorts_last(string sql, string category)
    {
        var statement = new Statement(sql[..^1], false, new Origin("f.sql", 1));

        var classification = Classifier.Classify(statement);

        Assert.Null(classification.Phase); // the plan sorts it after Model.Last
        Assert.Equal(category, classification.Category);
        Assert.Equal("ok", classification.Verdict);
    }

    // SET NAMES and SET SQL DIALECT carry Phase.Dialect; the other client-side commands classify to a
    // category with a null phase — they are recognised so they are never sent, not ordered.
    public static readonly (string Sql, Phase? Expected, string Category)[] ClientRows =
    [
        ("SET NAMES UTF8;", Phase.Dialect, "names"),
        ("SET TRANSACTION;", null, "tx"),
        ("SET AUTODDL ON;", null, "isql"),
        ("SHOW DATABASES;", null, "isql"),
        ("COMMIT;", null, "tx"),
        ("QUIT;", null, "isql"),
    ];

    public static IEnumerable<object?[]> ClientCorpus() =>
        ClientRows.Select(r => new object?[] { r.Sql, r.Expected, r.Category });

    [Theory]
    [MemberData(nameof(ClientCorpus))]
    public void Client_side_commands_are_recognized_never_sent(string sql, Phase? expected, string category)
    {
        var statement = new Statement(sql[..^1], false, new Origin("f.sql", 1));

        var classification = Classifier.Classify(statement);

        Assert.Equal(expected, classification.Phase);
        Assert.Equal(category, classification.Category);
        Assert.False(classification.Executable);
    }

    [Fact]
    public void The_dialect_directive_carries_the_dialect_number()
    {
        var statement = new Statement("SET SQL DIALECT 3", false, new Origin("f.sql", 1));

        var classification = Classifier.Classify(statement);

        Assert.Equal(Phase.Dialect, classification.Phase);
        Assert.Equal("dialect", classification.Category);
        Assert.Equal("3", classification.Name);
        Assert.False(classification.Executable);
    }

    [Fact]
    public void The_charset_comment_is_read_from_the_text()
    {
        var comment = new Statement("-- Default character set: UTF8", false, new Origin("f.sql", 1), Kind.Comment);

        var classification = Classifier.Classify(comment);

        Assert.Equal(Phase.Dialect, classification.Phase);
        Assert.Equal("charset", classification.Category);
        Assert.Equal("UTF8", classification.Name);
        Assert.False(classification.Executable);
    }

    [Fact]
    public void A_plain_comment_is_a_comment()
    {
        var comment = new Statement("-- a note", false, new Origin("f.sql", 1), Kind.Comment);

        var classification = Classifier.Classify(comment);

        Assert.Null(classification.Phase);
        Assert.Equal("comment", classification.Category);
        Assert.False(classification.Executable);
    }

    [Theory]
    [InlineData("COMMENT ON COLUMN T.X IS 'y';", "table")]
    [InlineData("COMMENT ON EXTERNAL FUNCTION F IS 'y';", "external_function")]
    [InlineData("COMMENT ON CHARACTER SET CS IS 'y';", "collation")]
    [InlineData("COMMENT ON PACKAGE BODY PK IS 'y';", "package")]
    [InlineData("COMMENT ON DATABASE IS 'y';", "database")]
    [InlineData("COMMENT ON SEQUENCE G IS 'y';", "generator")]
    public void Comment_on_carries_the_object_kind(string sql, string category)
    {
        var statement = new Statement(sql[..^1], false, new Origin("f.sql", 1));

        var classification = Classifier.Classify(statement);

        Assert.Equal(Phase.Comment, classification.Phase);
        Assert.Equal(category, classification.Category);
    }

    [Fact]
    public void Create_or_alter_counts_as_one_verb()
    {
        var statement = new Statement("CREATE OR ALTER PROCEDURE P AS BEGIN END", false, new Origin("f.sql", 1));

        var classification = Classifier.Classify(statement);

        Assert.Equal(Phase.Routine, classification.Phase);
    }

    [Fact]
    public void An_external_routine_belongs_with_the_stubs()
    {
        var statement = new Statement(
            "CREATE FUNCTION F (A INT) RETURNS INT EXTERNAL NAME 'm!f' ENGINE UDR", false, new Origin("f.sql", 1));

        var classification = Classifier.Classify(statement);

        Assert.Equal(Phase.RoutineStub, classification.Phase);
        Assert.Equal("function", classification.Category);
    }

    [Fact]
    public void A_package_header_is_a_stub_its_body_is_a_routine()
    {
        var header = Classifier.Classify(new Statement("CREATE PACKAGE PK AS BEGIN END", false, new Origin("f", 1)));
        var body = Classifier.Classify(new Statement("CREATE OR ALTER PACKAGE BODY PK AS BEGIN END", false, new Origin("f", 2)));

        Assert.Equal(Phase.RoutineStub, header.Phase);
        Assert.Equal(Phase.Routine, body.Phase);
    }

    [Theory]
    [InlineData("CREATE TRIGGER TR FOR T ACTIVE BEFORE INSERT AS BEGIN END", Phase.Trigger)]
    [InlineData("CREATE TRIGGER TR ACTIVE ON CONNECT AS BEGIN END", Phase.TriggerDdl)]
    [InlineData("CREATE TRIGGER TR ACTIVE AFTER UPDATE POSITION 1 ON T AS BEGIN END", Phase.Trigger)]
    [InlineData("CREATE TRIGGER TR ACTIVE BEFORE INSERT OR UPDATE ON T AS BEGIN END", Phase.Trigger)]
    [InlineData("CREATE TRIGGER TR ACTIVE BEFORE ANY DDL STATEMENT AS BEGIN END", Phase.TriggerDdl)]
    [InlineData("CREATE TRIGGER TR AS BEGIN END", Phase.TriggerDdl)] // unrecognised → late: it cannot fire on the rest
    public void Trigger_tails_decide_the_phase(string sql, Phase expected)
    {
        var classification = Classifier.Classify(new Statement(sql, false, new Origin("f", 1)));

        Assert.Equal(expected, classification.Phase);
    }

    [Theory]
    [InlineData("ALTER TABLE T ADD CONSTRAINT PK PRIMARY KEY (ID);", Phase.Key)]
    [InlineData("ALTER TABLE T ADD CONSTRAINT U UNIQUE (ID);", Phase.Key)]
    [InlineData("ALTER TABLE T ADD CONSTRAINT C CHECK (ID > 0);", Phase.Check)]
    [InlineData("ALTER TABLE T ADD CONSTRAINT FK FOREIGN KEY (ID) REFERENCES P (ID);", Phase.ForeignKey)]
    [InlineData("ALTER TABLE T ADD CONSTRAINT SK UNIQUE (ID);", Phase.Key)]
    public void Alter_table_add_constraint_shapes_split_four_ways(string sql, Phase expected)
    {
        var classification = Classifier.Classify(new Statement(sql[..^1], false, new Origin("f", 1)));

        Assert.Equal(expected, classification.Phase);
    }

    [Fact]
    public void Unique_and_descending_modifiers_are_skipped()
    {
        var classification = Classifier.Classify(
            new Statement("CREATE UNIQUE DESCENDING INDEX I ON T (ID DESC)", false, new Origin("f", 1)));

        Assert.Equal(Phase.Index, classification.Phase);
        Assert.Equal("I", classification.Name);
    }

    [Fact]
    public void Global_temporary_tables_are_tables()
    {
        var classification = Classifier.Classify(
            new Statement("CREATE GLOBAL TEMPORARY TABLE GT (ID INT) ON COMMIT PRESERVE ROWS", false, new Origin("f", 1)));

        Assert.Equal(Phase.Table, classification.Phase);
    }

    [Fact]
    public void Alter_table_with_no_recognised_constraint_is_a_table_alter()
    {
        var classification = Classifier.Classify(
            new Statement("ALTER TABLE T ALTER COLUMN X TO Y", false, new Origin("f", 1)));

        Assert.Equal(Phase.TableAlter, classification.Phase);
    }

    [Fact]
    public void Unknown_input_refuses_with_the_head_word()
    {
        var classification = Classifier.Classify(new Statement("FOO BAR BAZ", false, new Origin("f.sql", 7)));

        Assert.Null(classification.Phase);
        Assert.Equal("unknown", classification.Verdict);
        Assert.Contains("unexpected", classification.Reason);
    }

    [Fact]
    public void A_script_owned_grant_is_a_grant_revoke_is_too()
    {
        Assert.Equal(Phase.Grant, Classifier.Classify(
            new Statement("REVOKE SELECT ON T FROM U", false, new Origin("f", 1))).Phase);
    }
}
