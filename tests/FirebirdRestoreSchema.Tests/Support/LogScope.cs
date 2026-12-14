namespace FirebirdRestoreSchema.Tests;

/// <summary>
/// Restores the process-wide <see cref="Log"/> — its writer and its level — to what they were when the
/// scope opened. The Log is static state shared by every test in the assembly, so a test class that
/// consumes it, itself or through the CLI, holds one per test: a field initializer opens it before the
/// test body, <see cref="IDisposable.Dispose"/> closes it after. What the test did to the Log ends with
/// the test.
/// </summary>
internal sealed class LogScope : IDisposable
{
    readonly TextWriter writer;
    readonly Level level;

    public LogScope()
    {
        writer = Log.Writer;
        level = Log.Level;
    }

    public void Dispose()
    {
        Log.SetWriter(writer);
        Log.SetLevel(level);
    }
}
