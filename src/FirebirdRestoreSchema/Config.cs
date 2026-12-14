using System.Globalization;

namespace FirebirdRestoreSchema;

/// <summary>Missing or contradictory connection settings.</summary>
public sealed class ConfigException(string message) : Exception(message);

/// <summary>Connection settings: command-line flags first, environment second. Port of the Python
/// predecessor's config.py.
///
/// ISC_USER / ISC_PASSWORD are the standard Firebird client variables — fbclient itself honours
/// them — so the restore only passes them through. The password is never accepted on the command
/// line (it would leak via ps).
///
/// The variable names are fb-dump's, so one .env serves both tools. What is deliberately absent is
/// an isolation setting: the transaction that applies DDL is fixed at read committed + record
/// version + WRITE + NO WAIT, and offering a choice there would mean offering ways to hang or to
/// block writers.</summary>
public static class Config
{
    public const string EnvDatabase = "FB_DATABASE";
    public const string EnvCharset = "FB_CHARSET";
    public const string EnvUser = "ISC_USER";
    public const string EnvPassword = "ISC_PASSWORD";
    public const string EnvRole = "FB_ROLE";
    public const string DefaultCharset = "UTF8";

    /// <summary>Connection settings: the numbers never locale-format, the names never re-case.</summary>
    public sealed record Settings(string Database, string? User, string? Password, string? Role, string Charset);

    /// <summary>Flags first, environment second, defaults last. The password comes from the
    /// environment or not at all.</summary>
    public static Settings Resolve(Func<string, string?> env, string? database = null,
        string? user = null, string? role = null, string? charset = null)
    {
        var db = database ?? env(EnvDatabase) ?? "";
        if (string.IsNullOrWhiteSpace(db))
        {
            throw new ConfigException($"no database given: use --database or set {EnvDatabase}");
        }
        return new Settings(
            Database: db.Trim(),
            User: user ?? env(EnvUser) ?? null,
            Password: env(EnvPassword) ?? null,
            Role: role ?? env(EnvRole) ?? null,
            Charset: NormCharset(charset ?? env(EnvCharset) ?? DefaultCharset));
    }

    public static string NormCharset(string value) =>
        value.Trim().ToUpperInvariant().Replace("-", "");
}
