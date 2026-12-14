namespace FirebirdRestoreSchema;

/// <summary>
/// Minimum level a message must have to pass <see cref="Log"/>. Ordered so that
/// <see cref="Log.Error"/> passes at every level and <see cref="Log.Debug"/> only at <see cref="Verbose"/>.
/// </summary>
public enum Level
{
    Quiet = 0,
    Normal = 1,
    Verbose = 2,
}

/// <summary>
/// Diagnostics on stderr. stdout is reserved for data (the ordered script of <c>--plan</c>, object names
/// in <c>--list</c>), so everything here goes to stderr and the tool stays pipe-friendly. No timestamps
/// and no log files: that is the caller's job (<c>tee</c>, a scheduler, a CI runner). The output is the
/// same on every platform and every run — two identical runs print identical stderr — <c>[TAG] message</c>
/// lines ending in <c>\n</c> (never <see cref="Environment.NewLine"/>), flushed after every line.
/// Verbatim copy of the dump's Log (the Python predecessor carries the same copy); the contract tests
/// keep the copies from drifting.
/// </summary>
public static class Log
{
    const string ErrorTag = "ERROR";
    const string WarningTag = "WARNING";
    const string InfoTag = "INFO";
    const string DebugTag = "DEBUG";

    static TextWriter writer = Console.Error;
    static Level level = Level.Normal;

    /// <summary>Where diagnostics go: the console's error stream until <see cref="SetWriter"/> is called.</summary>
    public static TextWriter Writer => writer;

    /// <summary>The gate: <see cref="Level.Normal"/> until <see cref="SetLevel"/> is called.</summary>
    public static Level Level => level;

    /// <summary>Redirects diagnostics (tests capture them with a <see cref="StringWriter"/>).</summary>
    public static void SetWriter(TextWriter value) => writer = value;

    /// <summary>Sets the gate: <see cref="Level.Quiet"/> keeps errors only, <see cref="Level.Verbose"/> adds debug.</summary>
    public static void SetLevel(Level value) => level = value;

    public static void Error(string message) => Emit(ErrorTag, message, Level.Quiet);

    public static void Warning(string message) => Emit(WarningTag, message, Level.Normal);

    public static void Info(string message) => Emit(InfoTag, message, Level.Normal);

    public static void Debug(string message) => Emit(DebugTag, message, Level.Verbose);

    static void Emit(string tag, string message, Level minLevel)
    {
        if (level < minLevel)
        {
            return;
        }

        writer.Write($"[{tag}] {message}\n");
        writer.Flush();
    }
}
