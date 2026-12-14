namespace FirebirdRestoreSchema.Tests;

/// <summary>The fixtures this repo's contract tests consume, and how they were recorded.</summary>
internal static class TestPaths
{
    private static string RepoRoot { get; } = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    /// <summary>The dump's own committed golden: fb-dump 2.2.0's script of the livecheck fixture database.</summary>
    public static string GoldenScript { get; } =
        Path.Combine(RepoRoot, "tests", "Fixtures", "goldens", "livecheck.script.sql");

    /// <summary>The same schema as the dump's numbered-preset tree, reconstructed from its tree golden.</summary>
    public static string GoldenTree { get; } =
        Path.Combine(RepoRoot, "tests", "Fixtures", "trees", "livecheck");

    /// <summary>The golden script's bytes — what every --plan output is compared against.</summary>
    public static byte[] GoldenScriptBytes() => File.ReadAllBytes(GoldenScript);
}
