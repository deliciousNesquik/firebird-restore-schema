using System.Text;

namespace FirebirdRestoreSchema.Tests;

public class ReportTests
{
    private readonly LogScope _scope = new();

    private static Failure FailureAt(int index, string message = "attempt to store a value into column failed",
        int attempts = 1) =>
        new(new Planned(
            new Statement("CREATE VIEW V AS SELECT 1", false, new Origin("11_VIEWS/V.sql", 3, index)),
            Phase.View, "view", "V"), Verdict.Retry, message, "SQLSTATE 42000", attempts);

    [Fact]
    public void Write_failed_writes_a_script_that_runs_again()
    {
        var path = Path.Combine(Path.GetTempPath(), "fb-restore-tests",
            Guid.NewGuid().ToString("N"), "failed.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var written = Report.WriteFailed(path,
            [FailureAt(7, message: "line one\nline two", attempts: 2)],
            source: "schema.sql", database: "db.fdb");

        Assert.Equal(1, written);
        var text = File.ReadAllText(path);
        Assert.Contains("-- Statements fb-restore could not apply.", text);
        Assert.Contains("-- Source:   schema.sql", text);
        Assert.Contains("-- Target:   db.fdb", text);
        Assert.Contains("-- 11_VIEWS/V.sql:3  view V  [retry]", text);
        Assert.Contains("--   line one", text);
        Assert.Contains("--   line two", text);
        Assert.Contains("CREATE VIEW V AS SELECT 1;", text);
        Assert.DoesNotContain('\r', text);
        // deterministic: two identical runs write identical files, no timestamp anywhere
        var second = path.Replace("failed.sql", "failed2.sql");
        Report.WriteFailed(second, [FailureAt(7, message: "line one\nline two", attempts: 2)],
            source: "schema.sql", database: "db.fdb");
        Assert.Equal(text, File.ReadAllText(second));
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    [Fact]
    public void Write_failed_streams_to_stdout_for_a_dash()
    {
        var original = Console.Out;
        try
        {
            var buffer = new StringWriter();
            Console.SetOut(buffer);
            Report.WriteFailed("-", [FailureAt(0)], source: "schema.sql", database: "db.fdb");
            Assert.Contains("CREATE VIEW V AS SELECT 1;", buffer.ToString());
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    [Fact]
    public void The_summary_says_what_is_durable_when_the_run_succeeded()
    {
        var stderr = new StringWriter();
        Log.SetWriter(stderr);
        var outcome = new Outcome { Applied = 3, PhasesCommitted = { Phase.Table, Phase.Grant } };

        Report.Summarise(outcome, total: 3);

        Assert.Contains("[INFO] Done: 3/3 applied, 0 failed; 2 phase(s) committed", stderr.ToString());
        Assert.DoesNotContain("NOT empty", stderr.ToString());
    }

    [Fact]
    public void The_summary_names_the_deferred_and_never_softens_durability()
    {
        var stderr = new StringWriter();
        Log.SetWriter(stderr);
        var outcome = new Outcome
        {
            Applied = 3,
            DeferredApplied = 1,
            Failures = { FailureAt(4) },
            PhasesCommitted = { Phase.Table },
        };

        Report.Summarise(outcome, total: 4);

        var text = stderr.ToString();
        Assert.Contains("[ERROR] Done: 3/4 applied (1 after retry), 1 failed; 1 phase(s) committed", text);
        Assert.Contains("The phases before it stay committed: the target is NOT empty any more.", text);
        Assert.Contains("Drop and recreate it before running fb-restore again.", text);
    }

    [Fact]
    public void The_summary_reports_a_replayed_commit()
    {
        var stderr = new StringWriter();
        Log.SetWriter(stderr);
        var outcome = new Outcome
        {
            Applied = 2,
            Isolated = 2,
            CommitFailed = Phase.ForeignKey,
            CommitMessage = "key size exceeds\nimplementation restriction",
        };

        Report.Summarise(outcome, total: 3);

        var text = stderr.ToString();
        Assert.Contains("Committing phase 'foreign_key' failed", text);
        Assert.Contains("    key size exceeds", text);
        Assert.Contains("    implementation restriction", text);
        Assert.Contains("the phase was replayed one statement at a time: 2 applied", text);
    }

    [Fact]
    public void Failures_print_with_evidence_tries_and_a_cap()
    {
        var stderr = new StringWriter();
        Log.SetWriter(stderr);
        var outcome = new Outcome
        {
            Failures =
            {
                FailureAt(0, attempts: 3),
                FailureAt(1),
                FailureAt(2),
            },
        };

        Report.PrintFailures(outcome, maxErrors: 2);

        var text = stderr.ToString();
        Assert.Contains("3 statement(s) could not be applied:", text);
        Assert.Contains("(SQLSTATE 42000, tried 3x)", text);
        Assert.Contains("…and 1 more; --write-failed FILE writes them all", text);
    }

    [Fact]
    public void The_transliteration_hint_names_the_charset()
    {
        var failure = new Failure(
            new Planned(new Statement("COMMENT ON TABLE T IS '★'", false, new Origin("f.sql", 1, 0)),
                Phase.Comment, "table", "T"),
            Verdict.Retry,
            "Cannot transliterate character between character sets",
            "SQLSTATE 42000", 1);

        Assert.Equal("the connection charset cannot represent this text; try --charset",
            Report.Hint(failure));
        Assert.Equal("", Report.Hint(FailureAt(0)));
    }
}
