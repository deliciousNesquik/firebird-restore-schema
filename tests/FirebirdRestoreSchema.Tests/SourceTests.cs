namespace FirebirdRestoreSchema.Tests;

public class SourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fb-restore-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private string Write(params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(_root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        return _root;
    }

    private string TreeWithManifest(string toml, params (string Path, string Content)[] files)
    {
        Write(files);
        File.WriteAllText(Path.Combine(_root, ".fb-dump.toml"), toml);
        return _root;
    }

    [Fact]
    public void A_single_script_file_reads_whole()
    {
        var file = Path.Combine(_root, "schema.sql");
        Directory.CreateDirectory(_root);
        File.WriteAllText(file, "CREATE DOMAIN D INTEGER;\n");

        var input = SourceReader.Read(file);

        Assert.False(input.Tree);
        var source = Assert.Single(input.Sources);
        Assert.Equal("schema.sql", source.Name);
        Assert.Equal("CREATE DOMAIN D INTEGER;\n", source.Text);
        Assert.Equal("", source.Category);
        Assert.False(source.Database);
    }

    [Fact]
    public void Stdin_reads_the_dash()
    {
        var original = Console.In;
        try
        {
            Console.SetIn(new StringReader("SELECT 1;\n"));
            var input = SourceReader.Read("-");
            var source = Assert.Single(input.Sources);
            Assert.Equal("<stdin>", source.Name);
            Assert.Equal("SELECT 1;\n", source.Text);
        }
        finally
        {
            Console.SetIn(original);
        }
    }

    [Fact]
    public void Neither_file_nor_directory_refuses()
    {
        var ex = Assert.Throws<SourceException>(
            () => SourceReader.Read(Path.Combine(_root, "no-such-thing")));

        Assert.Contains("neither a file, a directory, nor", ex.Message);
    }

    [Fact]
    public void A_tree_reads_every_sql_file_in_path_order()
    {
        var tree = TreeWithManifest("version = 1\n",
            ("07_TABLES/A.sql", "CREATE TABLE A (ID INT);"),
            ("01_ROLES/R.sql", "CREATE ROLE R;"),
            ("13_TRIGGERS/TR.sql", "CREATE TRIGGER TR FOR T BEFORE INSERT AS BEGIN END;"));

        var input = SourceReader.Read(tree);

        Assert.True(input.Tree);
        Assert.Equal(3, input.Sources.Count);
        Assert.Equal(["01_ROLES/R.sql", "07_TABLES/A.sql", "13_TRIGGERS/TR.sql"],
            input.Sources.Select(s => s.Name));
        Assert.All(input.Sources, s => Assert.DoesNotContain('\\', s.Name));
    }

    [Fact]
    public void Manifest_version_2_refuses()
    {
        var tree = TreeWithManifest("version = 2\n", ("A.sql", "CREATE TABLE A (ID INT);"));

        var ex = Assert.Throws<SourceException>(() => SourceReader.Read(tree));

        Assert.Contains("layout version 2 is not supported", ex.Message);
        Assert.Contains("expected 1", ex.Message);
    }

    [Fact]
    public void Unknown_category_keys_in_dirs_refuse()
    {
        var tree = TreeWithManifest("[dirs]\nwhatnot = \"07_X\"\n", ("A.sql", "CREATE TABLE A (ID INT);"));

        var ex = Assert.Throws<SourceException>(() => SourceReader.Read(tree));

        Assert.Contains("[dirs] must map known categories", ex.Message);
    }

    [Fact]
    public void A_tree_without_a_manifest_warns_and_still_reads()
    {
        var tree = Write(("A.sql", "CREATE TABLE A (ID INT);"));

        var input = SourceReader.Read(tree);

        Assert.Single(input.Sources);
        Assert.Equal("", input.Sources[0].Category);
        Assert.Contains(input.Warnings, w => w.Contains("has no .fb-dump.toml"));
    }

    [Fact]
    public void A_tree_with_no_sql_files_refuses()
    {
        var tree = Write(("notes.txt", "hello"));
        File.WriteAllText(Path.Combine(tree, ".fb-dump.toml"), "version = 1\n");

        var ex = Assert.Throws<SourceException>(() => SourceReader.Read(tree));

        Assert.Contains("contains no .sql files", ex.Message);
    }

    [Fact]
    public void Manifest_dirs_assign_categories_and_flag_the_database_file()
    {
        var tree = TreeWithManifest(
            "version = 1\ndatabase = \"DATABASE.sql\"\n\n[dirs]\ntable = \"07_TABLES\"\ntrigger = \"13_TRIGGERS\"\n",
            ("07_TABLES/A.sql", "CREATE TABLE A (ID INT);"),
            ("13_TRIGGERS/TR.sql", "CREATE TRIGGER TR FOR T BEFORE INSERT AS BEGIN END;"),
            ("DATABASE.sql", "SET SQL DIALECT 3;"));

        var input = SourceReader.Read(tree);

        Assert.Equal("table", input.Sources.Single(s => s.Name == "07_TABLES/A.sql").Category);
        Assert.Equal("trigger", input.Sources.Single(s => s.Name == "13_TRIGGERS/TR.sql").Category);
        var database = input.Sources.Single(s => s.Name == "DATABASE.sql");
        Assert.True(database.Database);
        Assert.Equal("", database.Category);
    }

    [Fact]
    public void Files_the_layout_does_not_account_for_warn()
    {
        var tree = TreeWithManifest(
            "version = 1\n\n[dirs]\ntable = \"07_TABLES\"\n",
            ("07_TABLES/A.sql", "CREATE TABLE A (ID INT);"),
            ("extra1.sql", "CREATE DOMAIN D1 INT;"),
            ("extra2.sql", "CREATE DOMAIN D2 INT;"),
            ("extra3.sql", "CREATE DOMAIN D3 INT;"),
            ("extra4.sql", "CREATE DOMAIN D4 INT;"));

        var input = SourceReader.Read(tree);

        Assert.Contains(input.Warnings, w =>
            w.Contains("4 file(s) the layout does not account for") && w.Contains("extra1.sql"));
    }

    [Fact]
    public void A_flat_layout_identifies_no_category_but_the_ddl_does_the_ordering()
    {
        var manifest = new Manifest(
            new Dictionary<string, string> { ["table"] = "", ["view"] = "" }, "DATABASE.sql");

        Assert.Equal("", manifest.CategoryOf("A.sql"));
        Assert.Equal("table",
            new Manifest(new Dictionary<string, string> { ["table"] = "07_TABLES" }, "DATABASE.sql")
                .CategoryOf("07_TABLES/A.sql"));
    }

    [Theory]
    [InlineData("a/b", "a_b")]
    [InlineData("a\\b", "a_b")]
    [InlineData("a:b", "a_b")]
    [InlineData("x..", "x")]
    [InlineData("con.sql", "con.sql_")]
    [InlineData("CON", "CON_")]
    [InlineData("COM1", "COM1_")]
    [InlineData("  name  ", "name")]
    [InlineData("Таблица", "Таблица")]
    [InlineData("A?B", "A_B")]
    public void Safe_component_is_the_dumps_file_name_rule(string name, string expected) =>
        Assert.Equal(expected, SourceReader.SafeComponent(name));

    [Fact]
    public void A_byte_order_mark_is_tolerated()
    {
        var file = Path.Combine(_root, "schema.sql");
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(file, "\uFEFFCREATE DOMAIN D INTEGER;\n"u8.ToArray());

        var input = SourceReader.Read(file);

        Assert.DoesNotContain('\uFEFF', input.Sources[0].Text);
    }
}
