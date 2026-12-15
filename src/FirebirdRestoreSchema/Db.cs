using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FirebirdSql.Data.FirebirdClient;

namespace FirebirdRestoreSchema;

/// <summary>Everything the restore knows about the database it is about to write to.</summary>
public sealed record Target(
    int Dialect,
    string Charset,
    double Engine,
    int PageSize,
    bool? DefaultSqlSecurity,   // null: unknown (Firebird 3 has no RDB$DATABASE); true = DEFINER
    IReadOnlyList<(string Kind, string Name)>? Objects = null)
{
    public IReadOnlyList<(string Kind, string Name)> Objects { get; init; } = Objects ?? [];

    /// <summary>The emptiness check: no user objects at all.</summary>
    public bool Empty => Objects.Count == 0;
}

/// <summary>The target cannot be reached or is not usable.</summary>
public sealed class ConnectException(string message) : Exception(message);

/// <summary>One opened target: the applying transaction, the probed facts, and the live connection.</summary>
public interface ISession : IDisposable
{
    ITx Tx { get; }
    Target Target { get; }
}

/// <summary>
/// Connecting to Firebird, and the transaction policy. Port of the Python predecessor's db.py — and,
/// like there, **the only module that knows the provider**. Everything above it talks to the
/// <see cref="ITx"/> protocol, which is what lets the whole engine be tested with no database and no
/// client library; the seams below (connection and transaction factories) are as wide as ADO.NET and
/// no wider, which is what lets this module be tested with no server.
///
/// Every transaction is **read committed + record version + NO WAIT** — WAIT could hang the process
/// on a lock conflict, NO WAIT fails fast — and the one that applies DDL is the only one that may
/// write: the options carry no Read flag, and without the provider's Read flag nothing else makes a
/// transaction read-only. The R0 spike proved both halves live. There are deliberately no
/// savepoints, and no isolation choice: offering one would mean offering ways to hang.
///
/// The client dialect is fixed when the connection is made and read-only after, so an input's SET
/// SQL DIALECT is honoured in the connection string, not after it — no process-global state, which
/// is one improvement over the predecessor.
/// </summary>
public static class Db
{
    /// <summary>The engine floor: Firebird 3.0 or newer (C5).</summary>
    public const double EngineMin = 3.0;

    /// <summary>One round trip that answers "is this database empty?". Three traps it is written
    /// around: RDB$SYSTEM_FLAG may be NULL and NULL means *user* (databases that began life on
    /// InterBase); RDB$FIELDS holds an auto-domain per table column, named RDB$nnn, which is not a
    /// user object; RDB$PACKAGES exists only from Firebird 3, which is why the engine version is
    /// checked first. The rows cap keeps a populated target from being read whole just to refuse it.</summary>
    internal const string ObjectsSql = """
        select 'table',     trim(r.rdb$relation_name)  from rdb$relations r
         where coalesce(r.rdb$system_flag,0)=0 and r.rdb$view_blr is null
        union all
        select 'view',      trim(r.rdb$relation_name)  from rdb$relations r
         where coalesce(r.rdb$system_flag,0)=0 and r.rdb$view_blr is not null
        union all
        select 'domain',    trim(f.rdb$field_name)     from rdb$fields f
         where coalesce(f.rdb$system_flag,0)=0 and f.rdb$field_name not starting with 'RDB$'
        union all
        select 'generator', trim(g.rdb$generator_name) from rdb$generators g
         where coalesce(g.rdb$system_flag,0)=0
        union all
        select 'exception', trim(e.rdb$exception_name) from rdb$exceptions e
         where coalesce(e.rdb$system_flag,0)=0
        union all
        select 'procedure', trim(p.rdb$procedure_name) from rdb$procedures p
         where coalesce(p.rdb$system_flag,0)=0
        union all
        select 'function',  trim(n.rdb$function_name)  from rdb$functions n
         where coalesce(n.rdb$system_flag,0)=0
        union all
        select 'trigger',   trim(t.rdb$trigger_name)   from rdb$triggers t
         where coalesce(t.rdb$system_flag,0)=0
        union all
        select 'index',     trim(i.rdb$index_name)     from rdb$indices i
         where coalesce(i.rdb$system_flag,0)=0
        union all
        select 'role',      trim(o.rdb$role_name)      from rdb$roles o
         where coalesce(o.rdb$system_flag,0)=0
        union all
        select 'collation', trim(c.rdb$collation_name) from rdb$collations c
         where coalesce(c.rdb$system_flag,0)=0
        rows 21
        """;

    internal const string PackagesSql = """
        select 'package', trim(k.rdb$package_name) from rdb$packages k
         where coalesce(k.rdb$system_flag,0)=0
        rows 21
        """;

    internal const string InfoSql = """
        select mon$sql_dialect, mon$page_size
          from mon$database
        """;

    // The database-level facts in one row: the default character set, the default SQL SECURITY for
    // objects without their own clause (Firebird 4+; on 3.0 the columns are null — under the engine
    // default nothing to warn about), and the engine version from the system context.
    internal const string DatabaseSql = """
        select rdb$character_set_name, rdb$sql_security,
               rdb$get_context('SYSTEM','ENGINE_VERSION')
          from rdb$database
        """;

    /// <summary>The seams: only as wide as ADO.NET, no provider type crosses either.</summary>
    internal static Func<string, IDbConnection> ConnectionFactory { get; set; } = cs => new FbConnection(cs);
    internal static Func<IDbConnection, FbTransactionOptions, IDbTransaction> TransactionFactory { get; set; } =
        (connection, options) => ((FbConnection)connection).BeginTransaction(options);

    /// <summary>The session factory: replaceable by a test like the other seams.</summary>
    internal static Func<Config.Settings, int?, ISession> SessionFactory { get; set; } = Open;

    /// <summary>
    /// The options of the transaction that applies DDL: read committed + record version + WRITE +
    /// NO WAIT. The provider sends exactly the flags set — without NoWait the server's WAIT applies,
    /// and without the Read flag this stays writable. Never BeginTransaction without them.
    /// </summary>
    internal static FbTransactionOptions WriteOptions() => new()
    {
        TransactionBehavior = FbTransactionBehavior.NoWait
            | FbTransactionBehavior.ReadCommitted
            | FbTransactionBehavior.RecVersion,
    };

    /// <summary>The same, read-only, for looking at the catalog before touching anything.</summary>
    internal static FbTransactionOptions ReadOptions() => new()
    {
        TransactionBehavior = FbTransactionBehavior.Read
            | FbTransactionBehavior.NoWait
            | FbTransactionBehavior.ReadCommitted
            | FbTransactionBehavior.RecVersion,
    };

    /// <summary>
    /// The provider's connection string. The DSN as given — alias, path, host/port prefix — split
    /// the way the provider's own builder spells it: the host and port into DataSource/Port, the rest
    /// into Database. A bare alias or path connects through DataSource=localhost with the port the
    /// caller's DSN carried (FirebirdClient's default is 3050; our private servers are not).
    /// Pooling off: a restore holds its attachment for one run and lets go. The dialect is fixed
    /// before the connection is made and read-only after — how an input's SET SQL DIALECT is honoured.
    /// </summary>
    public static string ConnectionString(Config.Settings settings, int? dialect)
    {
        var database = settings.Database;
        string host = "localhost";
        var port = 3050;
        var colon = database.LastIndexOf(':');
        if (colon >= 0 && !Uri.IsWellFormedUriString(database, UriKind.Absolute))
        {
            var prefix = database[..colon];
            database = database[(colon + 1)..];
            var slash = prefix.LastIndexOf('/');
            if (slash >= 0)
            {
                host = prefix[..slash];
                port = int.Parse(prefix[(slash + 1)..], CultureInfo.InvariantCulture);
            }
            else
            {
                host = prefix;
            }
        }
        var builder = new FbConnectionStringBuilder
        {
            DataSource = host,
            Port = port,
            Database = database,
            Charset = settings.Charset,
            Pooling = false,
            Dialect = dialect ?? 3,
        };
        if (settings.User is { } user)
        {
            builder.UserID = user;
        }
        else
        {
            // No user given: Firebird's own default is SYSDBA (isql does the same). The provider's
            // no-user path tries trusted authentication through SSPI, which on macOS probes secur32
            // and fails — the R5 live gate's finding; an explicit SYSDBA keeps the SRP path.
            builder.UserID = "SYSDBA";
        }
        if (settings.Password is { } password)
        {
            builder.Password = password;
        }
        if (settings.Role is { } role)
        {
            builder.Role = role;
        }
        return builder.ConnectionString;
    }

    /// <summary>Open the target, probe it, and return the session — or refuse before any write.</summary>
    public static ISession Open(Config.Settings settings, int? dialect)
    {
        IDbConnection connection;
        try
        {
            connection = ConnectionFactory(ConnectionString(settings, dialect));
            connection.Open();
        }
        catch (Exception ex)
        {
            Log.Debug(ex.StackTrace ?? ex.ToString());
            throw new ConnectException($"cannot connect to {settings.Database}: {ex.Message}");
        }
        try
        {
            var target = Probe(connection);
            Log.Debug($"target: Firebird {target.Engine}, dialect {target.Dialect}, "
                      + $"charset {(target.Charset.Length > 0 ? target.Charset : "?")}, "
                      + $"page size {target.PageSize}");
            return new ProviderSession(connection, target);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Read what the target is, before writing anything to it.</summary>
    public static Target Probe(IDbConnection connection)
    {
        var (dialect, pageSize) = ReadMon(connection);
        var (charset, security, version) = ReadDatabase(connection);
        var engine = ParseEngine(version);
        if (engine != 0 && engine < EngineMin)
        {
            throw new ConnectException($"Firebird {engine} is out of scope; fb-restore needs 3.0 or newer");
        }
        var objects = ExistingObjects(connection, engine);
        return new Target(dialect, charset, engine, pageSize, security, objects);
    }

    /// <summary>User objects already in the database, capped — the emptiness check. Read in a
    /// read-only NO WAIT transaction of our own, never through the provider's default one.</summary>
    public static List<(string Kind, string Name)> ExistingObjects(IDbConnection connection, double engine)
    {
        using var transaction = TransactionFactory(connection, ReadOptions());
        var found = Rows(connection, transaction, ObjectsSql);
        if (engine >= EngineMin)
        {
            found.AddRange(Rows(connection, transaction, PackagesSql));
        }
        return found;
    }

    private static (int Dialect, int PageSize) ReadMon(IDbConnection connection)
    {
        try
        {
            using var transaction = TransactionFactory(connection, ReadOptions());
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = InfoSql;
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                throw new ConnectException("cannot read the target's MON$DATABASE: it answered no rows");
            }
            return (
                Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
                Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture));
        }
        catch (ConnectException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // a catalog we cannot read is infrastructure
            throw new ConnectException($"cannot read the target's information: {ex.Message}");
        }
    }

    private static (string Charset, bool? Security, string Version) ReadDatabase(IDbConnection connection)
    {
        try
        {
            using var transaction = TransactionFactory(connection, ReadOptions());
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = DatabaseSql;
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                throw new ConnectException("cannot read the target's RDB$DATABASE: it answered no rows");
            }
            return (
                reader.IsDBNull(0) ? "" : reader.GetValue(0).ToString()?.Trim() ?? "",
                reader.IsDBNull(1) ? null : Convert.ToBoolean(reader.GetValue(1)),
                reader.IsDBNull(2) ? "" : reader.GetValue(2).ToString()?.Trim() ?? "");
        }
        catch (ConnectException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // a database-level read that fails is the engine default (INVOKER) until proven otherwise
            Log.Debug($"the target's database-level facts could not be read: {ex.Message}");
            return ("", null, "");
        }
    }

    private static List<(string Kind, string Name)> Rows(
        IDbConnection connection, IDbTransaction transaction, string sql)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var rows = new List<(string, string)>();
            while (reader.Read())
            {
                rows.Add((reader.GetValue(0).ToString()?.Trim() ?? "",
                    reader.GetValue(1).ToString()?.Trim() ?? ""));
            }
            return rows;
        }
        catch (Exception ex)
        {
            // a catalog we cannot read is infrastructure
            throw new ConnectException($"cannot read the catalog of the target: {ex.Message}");
        }
    }

    private static readonly Regex VersionRegex = new("(\\d+\\.\\d+)", RegexOptions.Compiled);

    /// <summary>"WI-V5.0.3.1047" or the engine context's "5.0.3" → 5.0; no recognisable version → 0,
    /// and the engine floor is not checked.</summary>
    public static double ParseEngine(string version)
    {
        var match = VersionRegex.Match(version);
        return match.Success
            ? double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
            : 0;
    }

    /// <summary>The provider exception as the classifier reads it: the SQLSTATE and the first ISC
    /// number it carries. The provider exposes no SQLCODE, and the multi-code aggregates the Python
    /// driver handed over arrive here as their first number — the live gate will tell whether the
    /// corpus needs more.</summary>
    internal sealed class ProviderError(FbException exception) : IEngineError
    {
        private readonly FbException _exception = exception;

        // The engine's own words, including the detail lines the provider stacks into the inner
        // exceptions ("SQL error code = …", "Column unknown …") — the predecessor's describe read
        // the same multi-line text from the driver.
        public string Message
        {
            get
            {
                var sb = new StringBuilder();
                for (var e = (Exception?)_exception; e is not null; e = e.InnerException)
                {
                    var line = e.Message.Trim();
                    if (line.Length > 0 && !sb.ToString().Contains(line))
                    {
                        sb.Append(line).Append('\n');
                    }
                }
                return sb.ToString().TrimEnd();
            }
        }

        public string? SqlState => _exception.SQLSTATE;

        public int? SqlCode => null;

        public IReadOnlyCollection<int> GdsCodes =>
            _exception.ErrorCode >= Isc.Base && Isc.IsJrd(_exception.ErrorCode)
                ? [_exception.ErrorCode]
                : Array.Empty<int>();

        public bool DriverInterfaceError =>
            string.IsNullOrEmpty(_exception.SQLSTATE) && _exception.ErrorCode == 0;
    }

    /// <summary>The applying transaction over an ADO.NET connection: one provider transaction per
    /// engine Begin, with the writable options. A commit that fails completes the provider
    /// transaction — Rollback then throws, and the engine's quiet rollback is already its answer
    /// (the R0 spike's finding).</summary>
    private sealed class ProviderTx(IDbConnection connection) : ITx
    {
        private IDbTransaction? _transaction;

        public void Begin()
        {
            _transaction?.Dispose();
            _transaction = TransactionFactory(connection, WriteOptions());
        }

        public void ExecuteImmediate(string sql)
        {
            // A PSQL body with :variables comes back from the engine's prepare as named input
            // parameters, and FirebirdClient refuses the execute until they are declared (isql
            // supplies nulls the same way; the engine ignores the values for DDL). The R5 gate
            // measured 36 Reid CDC procedures failing without this declaration.
            using var command = connection.CreateCommand();
            command.Transaction = _transaction;
            command.CommandText = sql;
            foreach (var marker in Script.ColonMarkers(sql))
            {
                command.Parameters.Add(new FbParameter(marker, DBNull.Value));
            }
            command.ExecuteNonQuery();
        }

        public void Commit()
        {
            _transaction?.Commit();
            _transaction = null;
        }

        public void Rollback()
        {
            try
            {
                _transaction?.Rollback();
            }
            finally
            {
                _transaction = null;
            }
        }
    }

    private sealed class ProviderSession(IDbConnection connection, Target target) : ISession
    {
        public ITx Tx { get; } = new ProviderTx(connection);
        public Target Target { get; } = target;

        public void Dispose()
        {
            try
            {
                connection.Dispose();
            }
            catch (Exception ex)
            {
                // we are on the way out anyway
                Log.Debug($"closing the connection failed: {ex.Message}");
            }
        }
    }
}
