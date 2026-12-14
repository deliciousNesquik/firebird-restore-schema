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
    public void Plan_of_the_golden_tree_is_byte_identical_to_the_script()
    {
        var stdout = new StringWriter();
        var code = Cli.Run(["--plan", TestPaths.GoldenTree], stdout, new StringWriter());

        Assert.Equal(0, code);
        Assert.Equal(GoldenBytes(), Encoding.UTF8.GetBytes(stdout.ToString()));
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
