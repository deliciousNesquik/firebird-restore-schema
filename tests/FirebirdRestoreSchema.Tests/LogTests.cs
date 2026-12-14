namespace FirebirdRestoreSchema.Tests;

public class LogTests
{
    // Log is static state shared by every test in the assembly: each test opens its own scope in the
    // field initializer, and what the test did to the Log ends with the test (see Support/LogScope.cs).
    private readonly LogScope _scope = new();

    [Fact]
    public void Info_goes_to_stderr_with_tag_and_newline()
    {
        var writer = new StringWriter();
        Log.SetWriter(writer);
        Log.SetLevel(Level.Normal);

        Log.Info("hello");

        Assert.Equal("[INFO] hello\n", writer.ToString());
        Assert.DoesNotContain('\r', writer.ToString());
    }

    [Theory]
    [InlineData(Level.Quiet, "[ERROR] e\n")] // warnings and info are suppressed, errors always pass
    [InlineData(Level.Normal, "[ERROR] e\n[WARNING] w\n[INFO] i\n")]
    [InlineData(Level.Verbose, "[ERROR] e\n[WARNING] w\n[INFO] i\n[DEBUG] d\n")]
    public void Level_gates_output(Level level, string expected)
    {
        var writer = new StringWriter();
        Log.SetWriter(writer);
        Log.SetLevel(level);

        Log.Error("e");
        Log.Warning("w");
        Log.Info("i");
        Log.Debug("d");

        Assert.Equal(expected, writer.ToString());
    }

    [Fact]
    public void Exit_codes_match_the_contract()
    {
        Assert.Equal(0, (int)ExitCode.Success);
        Assert.Equal(1, (int)ExitCode.Infrastructure);
        Assert.Equal(2, (int)ExitCode.Usage);
        Assert.Equal(3, (int)ExitCode.Incomplete);
    }

    [Fact]
    public void LogScope_restores_the_writer_and_the_level()
    {
        var writer = new StringWriter();
        var originalWriter = Log.Writer;
        var originalLevel = Log.Level;

        Log.SetWriter(writer);
        Log.SetLevel(Level.Verbose);
        _scope.Dispose();

        Assert.Same(originalWriter, Log.Writer);
        Assert.Equal(originalLevel, Log.Level);
    }
}
