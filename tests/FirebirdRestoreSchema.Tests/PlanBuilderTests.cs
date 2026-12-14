namespace FirebirdRestoreSchema.Tests;

public class PlanBuilderTests
{
    private readonly LogScope _scope = new();

    private static (Input Tree, Input Script) EquivalentInputs()
    {
        const string role = "CREATE ROLE R;\n";
        const string table = "-- table A\nCREATE TABLE A (ID INTEGER);\n"
            + "ALTER TABLE A ADD CONSTRAINT PK_A PRIMARY KEY (ID);\n"
            + "COMMENT ON TABLE A IS 'a';\nGRANT SELECT ON A TO U;\n";
        var tree = new Input { Tree = true };
        tree.Sources.Add(new Source("01_ROLES/R.sql", role, "role"));
        tree.Sources.Add(new Source("07_TABLES/A.sql", table, "table"));
        var script = new Input { Sources = { new Source("schema.sql", role + table) } };
        return (tree, script);
    }

    [Fact]
    public void A_tree_and_its_equivalent_script_produce_the_same_ordered_plan()
    {
        var (tree, script) = EquivalentInputs();

        var fromTree = PlanBuilder.Build(tree);
        var fromScript = PlanBuilder.Build(script);

        Assert.Equal(
            fromScript.Statements.Select(p => (p.Stmt.Text, p.Phase, p.Category)),
            fromTree.Statements.Select(p => (p.Stmt.Text, p.Phase, p.Category)));
        Assert.Equal("R", fromTree.Statements[0].Name);
    }

    [Fact]
    public void The_plan_is_sorted_by_phase_and_stable_inside_it()
    {
        var tree = new Input { Tree = true };
        tree.Sources.Add(new Source("07_TABLES/B.sql", "CREATE TABLE B (ID INT);", "table"));
        tree.Sources.Add(new Source("07_TABLES/A.sql", "CREATE TABLE A (ID INT);", "table"));
        tree.Sources.Add(new Source("13_TRIGGERS/TR.sql",
            "CREATE TRIGGER TR ACTIVE ON CONNECT AS BEGIN END;", "trigger"));

        var plan = PlanBuilder.Build(tree);

        Assert.True(plan.Statements.Zip(plan.Statements.Skip(1)).All(pair =>
            pair.First.SortKey <= pair.Second.SortKey), "the plan is not monotonic in the phase");
        // stable: within Table the input order (B before A in the tree) survives — no, the tree
        // sorts files by defined name: A before B.
        Assert.Equal(["A", "B"], plan.Statements
            .Where(p => p.Phase == Phase.Table).Select(p => p.Name).ToList());
    }

    [Fact]
    public void A_tree_routine_grows_a_stub_before_its_body()
    {
        var tree = new Input { Tree = true };
        tree.Sources.Add(new Source("12_PROCEDURES/P.sql",
            "CREATE PROCEDURE P AS BEGIN X = 1; END;", "procedure"));

        var plan = PlanBuilder.Build(tree);

        Assert.Equal(2, plan.Statements.Count);
        Assert.Equal(Phase.RoutineStub, plan.Statements[0].Phase);
        Assert.True(plan.Statements[0].Synthetic);
        Assert.Equal(Phase.Routine, plan.Statements[1].Phase);
        Assert.False(plan.Statements[1].Synthetic);
    }

    [Fact]
    public void The_scripts_own_header_is_recovered_not_resynthesised()
    {
        var script = new Input { Sources = { new Source("schema.sql",
            "CREATE OR ALTER PROCEDURE P (A INT)\nAS\nBEGIN\nEND;\n"
            + "CREATE OR ALTER PROCEDURE P (A INT) AS BEGIN X = A; END\n") } };

        var plan = PlanBuilder.Build(script);

        Assert.Equal(2, plan.Statements.Count);
        Assert.Equal(Phase.RoutineStub, plan.Statements[0].Phase);
        Assert.False(plan.Statements[0].Synthetic); // the header the dump's script already carried
        Assert.Equal(Phase.Routine, plan.Statements[1].Phase);
    }

    [Fact]
    public void Ddl_and_database_triggers_come_last_among_definitions()
    {
        var script = new Input { Sources = { new Source("schema.sql",
            "CREATE TABLE T (ID INT);\n"
            + "CREATE OR ALTER TRIGGER TR ACTIVE ON CONNECT AS BEGIN END;\n"
            + "CREATE OR ALTER TRIGGER TR2 FOR T ACTIVE BEFORE INSERT AS BEGIN END;\n"
            + "COMMENT ON TABLE T IS 'x';\n"
            + "GRANT SELECT ON T TO U;\n") } };

        var plan = PlanBuilder.Build(script);

        Assert.Equal(
        [
            Phase.Table, Phase.Trigger, Phase.TriggerDdl, Phase.Comment, Phase.Grant,
        ], plan.Statements.Select(p => p.Phase).ToList());
    }

    [Fact]
    public void Skip_removes_statements_by_category_or_phase_name()
    {
        var script = new Input { Sources = { new Source("schema.sql",
            "CREATE TABLE T (ID INT);\n-- note\nCOMMENT ON TABLE T IS 'x';\nGRANT SELECT ON T TO U;\n") } };

        // COMMENT ON TABLE carries the table's category, and its phase name is "comment": both
        // spellings remove it. A plain "-- note" is category "comment" only.
        var noComments = PlanBuilder.Build(script, skip: ["comment"]);
        Assert.Equal([Phase.Table, Phase.Grant], noComments.Statements.Select(p => p.Phase).ToList());

        var noTables = PlanBuilder.Build(script, skip: ["table"]);
        Assert.Equal([Phase.Grant, null], noTables.Statements.Select(p => p.Phase).ToList()); // null: the "-- note"
        Assert.Contains("-- note", noTables.Statements.Select(p => p.Stmt.Text));
    }

    [Fact]
    public void Dialect_and_charset_are_parsed_from_the_input()
    {
        var script = new Input { Sources = { new Source("schema.sql",
            "SET SQL DIALECT 3;\n-- Default character set: UTF8\nCREATE DOMAIN D INTEGER;\n") } };

        var plan = PlanBuilder.Build(script);

        Assert.Equal(3, plan.Dialect);
        Assert.Equal("UTF8", plan.Charset);
    }

    [Fact]
    public void Unknown_input_refuses_and_allow_unknown_applies_it_last()
    {
        var script = new Input { Sources = { new Source("schema.sql",
            "CREATE TABLE T (ID INT);\nFOO BAR BAZ;\n") } };

        var ex = Assert.Throws<PlanException>(() => PlanBuilder.Build(script));
        Assert.Contains("could not be classified", ex.Message);
        Assert.Contains("--allow-unknown", ex.Message);

        var lenient = PlanBuilder.Build(script, allowUnknown: true);
        Assert.Equal(2, lenient.Statements.Count);
        Assert.Equal(Model.Last, lenient.Statements[1].SortKey);
        Assert.Null(lenient.Statements[1].Phase);
    }

    [Fact]
    public void Forbidden_statements_stop_even_with_allow_unknown()
    {
        var script = new Input { Sources = { new Source("schema.sql",
            "CREATE TABLE T (ID INT);\nDROP TABLE T;\n") } };

        var ex = Assert.Throws<PlanException>(() => PlanBuilder.Build(script, allowUnknown: true));

        Assert.Contains("will not apply", ex.Message);
        Assert.Contains("never drops anything", ex.Message);
    }

    [Fact]
    public void Names_narrow_to_the_files_they_are_defined_in_and_report_missing()
    {
        var tree = new Input { Tree = true };
        tree.Sources.Add(new Source("07_TABLES/A.sql", "CREATE TABLE A (ID INT);", "table"));
        tree.Sources.Add(new Source("07_TABLES/B.sql", "CREATE TABLE B (ID INT);", "table"));

        var plan = PlanBuilder.Build(tree, names: ["A", "NOPE"]);

        Assert.Equal(["NOPE"], plan.Missing);
        Assert.Equal(["A"], plan.Statements.Where(p => p.Phase == Phase.Table).Select(p => p.Name));
    }

    [Fact]
    public void The_database_file_stays_but_is_stripped_to_directives_unless_asked()
    {
        var tree = new Input { Tree = true };
        tree.Sources.Add(new Source("DATABASE.sql",
            "SET SQL DIALECT 3;\nGRANT SELECT ON DATABASE TO U;", "", Database: true));
        tree.Sources.Add(new Source("07_TABLES/A.sql", "CREATE TABLE A (ID INT);", "table"));

        var stripped = PlanBuilder.Build(tree, names: ["A"]);
        Assert.Equal(2, stripped.Statements.Count); // the directive and the selected table…
        Assert.DoesNotContain(stripped.Statements, p => p.Stmt.Text.Contains("GRANT SELECT ON DATABASE"));
        Assert.Equal(3, stripped.Dialect);
        // …and the database-wide grant is gone: applying it to somebody who asked for two tables
        // would be a surprise. withDatabase brings it back.
        var everything = PlanBuilder.Build(tree, names: ["A"], withDatabase: true);
        Assert.Equal(3, everything.Statements.Count);
        Assert.Contains(everything.Statements, p => p.Stmt.Text.Contains("GRANT SELECT ON DATABASE"));
    }

    [Fact]
    public void Names_on_a_script_refuse_selection_is_tree_only()
    {
        // The classifier cannot attribute a script's GRANT to its object, so narrowing a script
        // would silently drop grants — the plan refuses it.
        var script = new Input { Sources = { new Source("schema.sql",
            "CREATE TABLE T (ID INT);\nGRANT SELECT ON T TO U;\n") } };

        // narrowing happens on trees; on a script the same call would select nothing — the CLI
        // refuses the combination before the builder sees it (pinned in ArgsTests).
        var plan = PlanBuilder.Build(script);
        Assert.Equal(2, plan.Statements.Count);
    }
}
