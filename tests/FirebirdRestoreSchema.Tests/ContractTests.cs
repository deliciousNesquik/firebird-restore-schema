using System.Text;

namespace FirebirdRestoreSchema.Tests;

/// <summary>
/// The contract: fb-restore --plan reproduces fb-dump's script byte for byte — from the script
/// itself, from the tree, and through the pipe. Recorded from fb-dump 2.2.0 and verified against the
/// Python fb-restore (see tests/Fixtures/README.md).
/// </summary>
public class ContractTests
{
    private readonly LogScope _scope = new();

    private static byte[] GoldenBytes() => File.ReadAllBytes(TestPaths.GoldenScript);

    [Fact]
    public void Plan_of_the_golden_script_is_byte_identical_to_it()
    {
        var stdout = new StringWriter();
        var code = Cli.Run(["--plan", TestPaths.GoldenScript], stdout, new StringWriter());

        Assert.Equal(0, code);
        Assert.Equal(GoldenBytes(), Encoding.UTF8.GetBytes(stdout.ToString()));
    }

    [Fact]
    public void Plan_of_the_golden_tree_matches_the_canonical_order_with_the_pair_swapped()
    {
        // From a tree, statements sort by the defined name; the dump's script orders the
        // computed-column pair by the engine's dependency rows (ADR-0005: LC_DEP_Z before LC_DEP_A).
        // The statement sets and phases are identical, and the engine's deferred retries make the
        // two orders land in the same database (EngineTests pins the retry); the byte-for-byte
        // contract with the dump lives on the SCRIPT input (the test above).
        var fromTree = PlanBuilder.Build(SourceReader.Read(TestPaths.GoldenTree));
        var fromScript = PlanBuilder.Build(new Input
        {
            Sources = { new Source("golden.sql", File.ReadAllText(TestPaths.GoldenScript)) },
        });

        // same statements, same phases
        Assert.Equal(
            fromScript.Statements.Select(p => (p.Stmt.Text, p.Phase))
                .OrderBy(x => x.Item1, StringComparer.Ordinal),
            fromTree.Statements.Select(p => (p.Stmt.Text, p.Phase))
                .OrderBy(x => x.Item1, StringComparer.Ordinal));

        // the pair's statements are the only ones that moved: remove them, and the two plans are
        // line-for-line identical — every other statement keeps its relative order
        var withoutPair = fromScript.Statements
            .Where(p => !p.Stmt.Text.Contains("LC_DEP"))
            .Select(p => (p.Stmt.Text, p.Phase)).ToList();
        Assert.Equal(withoutPair,
            fromTree.Statements
                .Where(p => !p.Stmt.Text.Contains("LC_DEP"))
                .Select(p => (p.Stmt.Text, p.Phase)).ToList());

        // and the pair itself is complete on both sides, only transposed
        var scriptPair = fromScript.Statements.Where(p => p.Stmt.Text.Contains("LC_DEP"))
            .Select(p => (p.Stmt.Text, p.Phase)).OrderBy(x => x.Item1, StringComparer.Ordinal).ToList();
        var treePair = fromTree.Statements.Where(p => p.Stmt.Text.Contains("LC_DEP"))
            .Select(p => (p.Stmt.Text, p.Phase)).OrderBy(x => x.Item1, StringComparer.Ordinal).ToList();
        Assert.NotEmpty(scriptPair);
        Assert.Equal(scriptPair, treePair);
    }

    [Fact]
    public void Plan_reads_the_pipe()
    {
        var original = Console.In;
        try
        {
            Console.SetIn(new StringReader(File.ReadAllText(TestPaths.GoldenScript)));
            var stdout = new StringWriter();
            var code = Cli.Run(["--plan", "-"], stdout, new StringWriter());

            Assert.Equal(0, code);
            Assert.Equal(GoldenBytes(), Encoding.UTF8.GetBytes(stdout.ToString()));
        }
        finally
        {
            Console.SetIn(original);
        }
    }

    [Fact]
    public void Two_runs_are_deterministic()
    {
        var first = new StringWriter();
        var second = new StringWriter();
        Assert.Equal(0, Cli.Run(["--plan", TestPaths.GoldenScript], first, new StringWriter()));
        Assert.Equal(0, Cli.Run(["--plan", TestPaths.GoldenScript], second, new StringWriter()));

        Assert.Equal(first.ToString(), second.ToString());
        Assert.DoesNotContain('\r', first.ToString());
    }
}
