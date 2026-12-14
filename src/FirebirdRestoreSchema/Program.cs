using System.Text;

namespace FirebirdRestoreSchema;

/// <summary>The process entry point: UTF-8 stdout without BOM, explicit newlines, whatever the platform.</summary>
public static class Program
{
    public static int Main(string[] args)
    {
        // The provider builds its character set table once, in its own static constructor, and
        // silently drops every set whose .NET encoding is not available yet — before this
        // registration, every code page, WIN1251 included (the dump's CatalogConnectionFactory
        // carries the same registration). It must run before the first touch of the provider.
        if (Environment.GetEnvironmentVariable("FB_SKIP_CODEPAGES") != "1")
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
        {
            AutoFlush = true,
        };
        return Cli.Run(args, stdout, Console.Error);
    }
}
