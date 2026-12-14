namespace FirebirdRestoreSchema.Tests;

public class ModelTests
{
    [Fact]
    public void Phase_enum_is_the_frozen_contract()
    {
        var names = Enum.GetNames<Phase>();
        Assert.Equal(
        [
            "Dialect", "Role", "Collation", "CharacterSet", "Udf", "Generator", "Exception",
            "Domain", "Table", "TableAlter", "Key", "RoutineStub", "Check", "ForeignKey",
            "Index", "IndexState", "View", "Routine", "Trigger", "TriggerDdl", "Comment", "Grant",
        ], names);
        Assert.Equal(21, (int)Phase.Grant);
        // A statement with no phase sorts after everything fb-dump can emit; it is not a member —
        // the enum stays byte-identical to the dump's.
        Assert.Equal(22, Model.Last);
    }

    [Fact]
    public void Category_keys_are_the_frozen_tree_walk_order()
    {
        Assert.Equal(
        [
            "role", "collation", "external_function", "generator", "exception", "domain",
            "table", "index", "function", "view", "procedure", "package", "trigger",
        ], Model.CategoryKeys);

        // The aliases are fb-dump's own --type words.
        Assert.Equal("external_function", Model.TypeAliases["udf"]);
        Assert.Equal("external_function", Model.TypeAliases["external-function"]);
        Assert.Equal("generator", Model.TypeAliases["sequence"]);
        Assert.Equal("procedure", Model.TypeAliases["proc"]);
        Assert.Equal("table", Model.TypeAliases["table"]);
    }

    [Fact]
    public void Statement_carries_text_psql_and_its_origin()
    {
        var origin = new Origin("07_TABLES/ACCOUNT.sql", 12, 3);
        var statement = new Statement("CREATE DOMAIN D INTEGER", false, origin);

        Assert.Equal("CREATE DOMAIN D INTEGER", statement.Text);
        Assert.False(statement.Psql);
        Assert.False(statement.Recovered);
        Assert.Equal(Kind.Sql, statement.Kind);
        Assert.Equal("07_TABLES/ACCOUNT.sql:12", origin.ToString());
    }

    [Fact]
    public void Planned_sort_key_puts_unclassified_last()
    {
        var statement = new Statement("INSERT INTO T VALUES (1)", false, new Origin("schema.sql", 1));
        var classified = new Planned(statement, Phase.Table);
        var unclassified = new Planned(statement, null, "dml");

        Assert.Equal((int)Phase.Table, classified.SortKey);
        Assert.Equal(Model.Last, unclassified.SortKey);
    }

    [Fact]
    public void Planned_carries_the_classification_details()
    {
        var statement = new Statement("SET NAMES UTF8", false, new Origin("schema.sql", 1), Kind.Directive);
        var planned = new Planned(statement, null, "dialect", "", Executable: false);

        Assert.True(planned.Executable == false);
        Assert.Equal("dialect", planned.Category);
        Assert.Equal("", planned.Name);
        Assert.False(planned.Synthetic);
    }

    [Fact]
    public void Plan_executable_filters_directives_and_comments()
    {
        var origin = new Origin("schema.sql", 1);
        var plan = new Plan(
        [
            new(new Statement("CREATE DOMAIN D INTEGER", false, origin), Phase.Domain),
            new(new Statement("-- note", false, origin, Kind.Comment), null, "", "", Executable: false),
            new(new Statement("SET TERM ^ ;", false, origin, Kind.Directive), null, "", "", Executable: false),
        ]);

        Assert.Equal(3, plan.Statements.Count);
        Assert.Single(plan.Executable());
    }

    [Fact]
    public void Plan_carries_dialect_charset_and_missing_names()
    {
        var plan = new Plan([], 3, "UTF8", ["NO_SUCH_TABLE"]);

        Assert.Equal(3, plan.Dialect);
        Assert.Equal("UTF8", plan.Charset);
        Assert.Equal(["NO_SUCH_TABLE"], plan.Missing);
    }
}
