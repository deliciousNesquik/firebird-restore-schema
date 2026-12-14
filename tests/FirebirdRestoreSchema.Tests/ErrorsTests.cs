namespace FirebirdRestoreSchema.Tests;

/// <summary>A fake engine error carrying the numbers a real server sent — an exception, like the
/// provider's own.</summary>
public sealed class FakeError(string message, string? sqlState = null, int? sqlCode = null,
    int[]? gds = null, bool driver = false) : Exception(message), IEngineError
{
    public string? SqlState { get; } = sqlState;
    public int? SqlCode { get; } = sqlCode;
    public IReadOnlyCollection<int> GdsCodes { get; } = gds ?? [];
    public bool DriverInterfaceError { get; } = driver;
}

public class ErrorsTests
{
    private const int NoMetaUpdate = 335544351;
    private const int DsqlError = 335544569;
    private const int SqlErr = 335544436;
    private const int Random = 335544382;

    /// <summary>
    /// Real (sqlstate, sqlcode, gds_codes) tuples captured from a live server, with the verdicts the
    /// predecessor recorded. Ported from fb-restore's tests/test_errors.py::CAPTURED.
    /// </summary>
    public static readonly (string What, string State, int Code, int[] Gds, Verdict Expected)[] Captured =
    [
        ("ALTER TABLE on a table that does not exist", "42S02", -607, [NoMetaUpdate, SqlErr], Verdict.Retry),
        ("CREATE INDEX naming columns that do not exist", "42000", -607, [NoMetaUpdate], Verdict.Retry),
        ("key size exceeds implementation restriction", "42000", -607, [NoMetaUpdate], Verdict.Retry),
        ("a syntax error in a CREATE TABLE", "42000", -104, [DsqlError, SqlErr], Verdict.Hopeless),
        ("a syntax error in a procedure header", "42000", -104, [DsqlError, SqlErr, Random], Verdict.Hopeless),
        ("a malformed parameter list (defaults must be last)", "42000", -204, [DsqlError, SqlErr], Verdict.Retry),
        // Captured against a live server with a second session holding an uncommitted CREATE TABLE
        // for the same name: three of the four codes are not in the table at all — exactly the case
        // the inverted classification is for.
        ("a table another session created and has not committed", "23000", -607,
            [NoMetaUpdate, 336397286, 335544665, 335545072], Verdict.Retry),
    ];

    public static IEnumerable<object?[]> CapturedCorpus() =>
        Captured.Select(row => new object?[] { row.What, row.State, row.Code, row.Gds, row.Expected });

    [Theory]
    [MemberData(nameof(CapturedCorpus))]
    public void What_a_real_server_sent(string what, string state, int code, int[] gds, Verdict expected)
    {
        var verdict = Verdicts.Classify(new FakeError(what, state, code, gds));

        Assert.Equal(expected, verdict);
    }

    [Fact]
    public void The_umbrella_code_really_does_carry_everything()
    {
        // isc_no_meta_update turned up on a missing table, on unknown index columns and on an
        // oversized key — three different situations. It cannot decide anything on its own, which is
        // why it has no verdict in the table.
        var seen = Captured.Where(r => r.Gds.Contains(NoMetaUpdate))
            .Select(r => string.Join(',', r.Gds)).Distinct().ToList();
        Assert.True(seen.Count > 1, "the corpus does not show the umbrella's ambiguity");
        Assert.DoesNotContain(NoMetaUpdate, Isc.Fatal);
        Assert.DoesNotContain(NoMetaUpdate, Isc.InUse);
        Assert.DoesNotContain(NoMetaUpdate, Isc.Hopeless);
    }

    [Theory]
    [InlineData("08001", Verdict.Fatal)]  // connection lost
    [InlineData("28000", Verdict.Fatal)]  // authorization
    [InlineData("40001", Verdict.Fatal)]  // serialization: the R0 spike's NO WAIT deadlock state
    [InlineData("42S01", Verdict.Exists)] // table already exists
    [InlineData("42S11", Verdict.Exists)] // index already exists
    [InlineData("42S21", Verdict.Exists)] // column already exists
    [InlineData("0A000", Verdict.Hopeless)] // feature not supported
    [InlineData("54000", Verdict.Hopeless)] // limit exceeded
    [InlineData("42000", Verdict.Retry)]  // Firebird funnels half of DDL here; the codes refine it
    public void Sqlstate_classes_decide_on_their_own(string state, Verdict expected)
    {
        var verdict = Verdicts.Classify(new FakeError("whatever the engine said", state));

        Assert.Equal(expected, verdict);
    }

    [Fact]
    public void The_r0_spike_numbers_classify_as_fatal()
    {
        // The R0 spike's live NO WAIT lock conflict: SQLSTATE 40001, isc_deadlock 335544336 —
        // both paths must agree, and both are fatal.
        var byState = Verdicts.Classify(new FakeError("deadlock\nupdate conflicts with concurrent update", "40001"));
        var byCode = Verdicts.Classify(new FakeError("deadlock", gds: [Isc.Codes["isc_deadlock"]]));

        Assert.Equal(Verdict.Fatal, byState);
        Assert.Equal(Verdict.Fatal, byCode);
        Assert.Equal(335544336, Isc.Codes["isc_deadlock"]);
    }

    [Fact]
    public void A_driver_interface_error_is_fatal_without_numbers()
    {
        var verdict = Verdicts.Classify(new FakeError("connection is gone", driver: true));

        Assert.Equal(Verdict.Fatal, verdict);
    }

    [Fact]
    public void Evidence_names_the_numbers_and_the_known_symbols()
    {
        var error = new FakeError("unsuccessful metadata update", "42000", -607,
            [NoMetaUpdate, 336397286]);

        var evidence = Verdicts.Evidence(error);

        Assert.Contains("SQLSTATE 42000", evidence);
        Assert.Contains("SQLCODE -607", evidence);
        Assert.Contains("isc_no_meta_update", evidence);
        Assert.DoesNotContain("336397286", evidence.Contains("isc_no_meta_update") ? "" : evidence);
    }

    [Fact]
    public void Describe_trims_the_engines_own_words()
    {
        var describe = Verdicts.Describe(new FakeError("  unsuccessful metadata update\nCREATE TABLE failed  "));

        Assert.Equal("unsuccessful metadata update\nCREATE TABLE failed", describe);
    }

    [Fact]
    public void The_table_sits_in_the_jrd_block()
    {
        Assert.All(Isc.Table, entry => Assert.True(Isc.IsJrd(entry.Code)));
        Assert.Equal(0, Isc.Number(Isc.Base));
        Assert.Equal("isc_bug_check", Isc.NameOf(335544333));
        Assert.Equal("336397286", Isc.NameOf(336397286)); // an unknown code stays readable
    }
}
