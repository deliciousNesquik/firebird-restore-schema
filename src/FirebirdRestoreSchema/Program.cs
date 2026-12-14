using System.Text;

namespace FirebirdRestoreSchema;

/// <summary>The process entry point: UTF-8 stdout without BOM, explicit newlines, whatever the platform.</summary>
public static class Program
{
    public static int Main(string[] args)
    {
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
        {
            AutoFlush = true,
        };
        return Cli.Run(args, stdout, Console.Error);
    }
}
