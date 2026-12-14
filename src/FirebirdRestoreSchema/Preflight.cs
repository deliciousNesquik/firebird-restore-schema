namespace FirebirdRestoreSchema;

/// <summary>One preflight finding: the level names what happens next.</summary>
public sealed record Finding(string Level, string Text)
{
    public const string Error = "error";
    public const string Warning = "warning";
    public const string Info = "info";

    public bool Fatal => Level == Error;
}

/// <summary>
/// What is checked before the first statement is sent. Cheapest and most destructive first: the
/// input is fully parsed before anything touches the database, and the database is looked at before
/// anything is written to it. Port of the Python predecessor's preflight.py, with the restore's own
/// addition: the target's default SQL SECURITY.
///
/// **A dialect mismatch is fatal.** Dialect 1 changes what double quotes mean (a string literal, not
/// an identifier) and what DATE is (a timestamp). Applying dialect-3 DDL to a dialect-1 database
/// does not fail loudly — it succeeds *differently*, which is worse. --force downgrades it to a
/// warning, because migrating a database from dialect 1 to 3 is a thing people do on purpose.
///
/// **A character-set mismatch is only ever a warning.** Restoring a WIN1251 dump into a UTF8
/// database is the most common deliberate migration there is, and where it genuinely breaks — index
/// key sizes — it breaks loudly on its own and gets a pointed hint in the failure report. Making it
/// fatal would put --force in every command line, which is how --force stops meaning anything.
///
/// **The default SQL SECURITY warning fires only when the target's default is DEFINER** (settled
/// 2026-12-14, and pinned by the R0 spike): clause-less objects keep NULL in their catalog rows and
/// take the target's default at use time, so under the engine default (INVOKER) nothing changes and
/// under DEFINER everything does. The dump carries no source default, so there is nothing to compare
/// against — the warning names the consequence instead.
/// </summary>
public static class Preflight
{
    /// <summary>Everything worth saying about applying this plan to this target.</summary>
    public static List<Finding> Inspect(Plan plan, Target target, bool force = false)
    {
        var outList = new List<Finding>
        {
            new(Finding.Info,
                $"Target: Firebird {target.Engine}, dialect {target.Dialect}, default charset "
                + $"{(target.Charset.Length > 0 ? target.Charset : "?")}, page size "
                + $"{(target.PageSize > 0 ? target.PageSize.ToString() : "?")}"
                + (target.DefaultSqlSecurity is true ? ", default SQL SECURITY DEFINER" : "")),
        };
        outList.AddRange(Dialect(plan, target, force));
        outList.AddRange(Charset(plan, target));
        outList.AddRange(Emptiness(target, force));
        outList.AddRange(SqlSecurity(target));
        return outList;
    }

    private static IEnumerable<Finding> Dialect(Plan plan, Target target, bool force)
    {
        var wanted = plan.Dialect;
        if (wanted is null || wanted == target.Dialect)
        {
            yield break;
        }
        if (target.Dialect < wanted)
        {
            var text = $"the input is dialect {wanted}, the target is dialect {target.Dialect}: "
                       + $"a dialect-{target.Dialect} database cannot hold it";
            yield return new Finding(force ? Finding.Warning : Finding.Error,
                text + (force ? " (--force given, continuing)"
                    : " — recreate the target, or pass --force"));
        }
        else
        {
            yield return new Finding(Finding.Warning,
                $"the input came from dialect {wanted}; the target is dialect {target.Dialect}");
        }
    }

    private static IEnumerable<Finding> Charset(Plan plan, Target target)
    {
        var wanted = plan.Charset;
        if (string.IsNullOrEmpty(wanted) || string.IsNullOrEmpty(target.Charset)
            || wanted.Equals(target.Charset, StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }
        yield return new Finding(Finding.Warning,
            $"the input came from a {wanted} database, the target's default is {target.Charset}: "
            + "columns declared without CHARACTER SET will take "
            + $"{target.Charset}, and index key sizes change with it");
    }

    private static IEnumerable<Finding> Emptiness(Target target, bool force)
    {
        if (target.Empty)
        {
            yield return new Finding(Finding.Info, "the target is empty");
            yield break;
        }
        var listed = string.Join(", ", target.Objects.Take(5).Select(o => $"{o.Kind} {o.Name}"));
        var more = target.Objects.Count > 5 ? "…" : "";
        var text = $"the target already holds user objects: {listed}{more}";
        if (force)
        {
            yield return new Finding(Finding.Warning, text
                + " — --force given; objects that already exist will keep their old definition");
        }
        else
        {
            yield return new Finding(Finding.Error, text
                + " — fb-restore is written for an empty database; drop and recreate it, or pass --force");
        }
    }

    private static IEnumerable<Finding> SqlSecurity(Target target)
    {
        if (target.DefaultSqlSecurity is not true)
        {
            yield break;
        }
        yield return new Finding(Finding.Warning,
            "the target's default SQL SECURITY is DEFINER: every object the dump writes without an "
            + "explicit clause will run as DEFINER. The dump carries no source default, so this "
            + "cannot be compared against what the source database had.");
    }
}
