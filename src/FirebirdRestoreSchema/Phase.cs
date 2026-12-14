namespace FirebirdRestoreSchema;

/// <summary>
/// Where a statement belongs in the *apply* order of the single-script output. The tree ignores
/// this — a file keeps its object's own order (definition, comments, grants). It matters only for
/// the single-script output, which sorts by phase so the result can be executed against an empty
/// database. The order encodes what depends on what: roles (grantees) come first because they
/// depend on nothing; tables are emitted without PK/UNIQUE so they never reference each other;
/// every routine is first created as a header with an empty body (a stub), which breaks call
/// cycles without a dependency graph — CHECKs, views, expression indices and real bodies may call
/// routines, so they follow the stubs; DDL triggers come dead last because, once created, they
/// fire on every statement that follows. The numeric values are a frozen contract: neither the names
/// nor their values may be reordered. Copied verbatim from the dump's Phase (the Python predecessor
/// carries the same copy); the contract tests keep the copies from drifting.
/// </summary>
public enum Phase
{
    Dialect = 0,        // SET SQL DIALECT, the charset comment
    Role = 1,           // grantees everywhere, depend on nothing
    Collation = 2,
    CharacterSet = 3,   // ALTER CHARACTER SET ... SET DEFAULT COLLATION
    Udf = 4,            // DECLARE EXTERNAL FUNCTION
    Generator = 5,
    Exception = 6,
    Domain = 7,         // column types depend on domains
    Table = 8,          // emitted without PK/UNIQUE, so tables never reference each other
    TableAlter = 9,     // identity, SQL SECURITY
    Key = 10,           // PRIMARY KEY, UNIQUE — a foreign key needs them
    RoutineStub = 11,   // headers with empty bodies, package headers, external routines
    Check = 12,         // a CHECK expression may call a routine, hence after the stubs
    ForeignKey = 13,    // after every table and key exists
    Index = 14,         // an expression index may call a routine too
    IndexState = 15,    // ALTER INDEX ... INACTIVE
    View = 16,          // may use routines, hence after the stubs
    Routine = 17,       // real bodies, any order — every callee exists as a stub
    Trigger = 18,       // bodies may call routines
    TriggerDdl = 19,    // fires on subsequent DDL, so dead last among definitions
    Comment = 20,
    Grant = 21,         // grantees may be roles, users or PSQL objects
}
