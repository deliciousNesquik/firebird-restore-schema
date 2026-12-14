using System.Collections;
using System.Data;

// The fakes implement ADO.NET interfaces whose setter/getter nullability annotations are asymmetric
// ([DisallowNull] getter with a nullable setter parameter). A fake that never stores null satisfies
// both sides; these four diagnostics are suppressed for this file only, never in product code.
#pragma warning disable CS8766, CS8767, CS8768, CS8769, CS8619, CS8604, CS8601, CS8602, CS8603

namespace FirebirdRestoreSchema.Tests;

/// <summary>Minimal ADO.NET fakes: enough of the provider surface for Probe and the session seams,
/// with query results keyed by SQL text. The long tail of the interfaces throws.</summary>
public sealed class FakeAdoConnection : IDbConnection
{
    public Dictionary<string, List<object?[]>> Results { get; } = new(StringComparer.Ordinal);
    public List<string> Executed { get; } = [];
    public string ConnectionString { get; set; } = "";
    public int OpenCount { get; private set; }
    public bool Disposed { get; private set; }
    public bool ThrowOnOpen { get; set; }

    public IDbTransaction BeginTransaction() => new FakeAdoTransaction();
    public IDbTransaction BeginTransaction(IsolationLevel il) => BeginTransaction();
    public void ChangeDatabase(string databaseName) { }
    public IDbCommand CreateCommand() => new FakeAdoCommand(this);
    public void Open() { if (ThrowOnOpen) throw new InvalidOperationException("host not found"); OpenCount++; }
    public void Close() { }
    public void Dispose() => Disposed = true;
    public string Database => "fake";
    public ConnectionState State => ConnectionState.Open;
    public int ConnectionTimeout => 15;
}

public sealed class FakeAdoTransaction : IDbTransaction
{
    public IDbConnection? Connection => null;
    public IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
    public void Commit() { }
    public void Rollback() { }
    public void Dispose() { }
}

public sealed class FakeAdoCommand(FakeAdoConnection connection) : IDbCommand
{
    public string CommandText { get; set; } = "";
    public IDbConnection? Connection { get; set; } = connection;
    public IDbTransaction? Transaction { get; set; }
    public int CommandTimeout { get; set; }
    public CommandType CommandType { get; set; }
    public IDataParameterCollection Parameters { get; } = new FakeAdoParameters();
    public UpdateRowSource UpdatedRowSource { get; set; }

    public void Cancel() { }
    public void Prepare() { }
    public IDbDataParameter CreateParameter() => throw new NotSupportedException();
    public int ExecuteNonQuery()
    {
        connection.Executed.Add(CommandText);
        return 0;
    }
    public object? ExecuteScalar() => null;
    public IDataReader ExecuteReader() => new FakeAdoReader(connection.Results.GetValueOrDefault(CommandText ?? "", []));
    public IDataReader ExecuteReader(CommandBehavior behavior) => ExecuteReader();
    public void Dispose() { }
}

public sealed class FakeAdoParameters : IDataParameterCollection
{
    public object? this[int index] { get => null; set { } }
    public object this[string name] { get => throw new NotSupportedException(); set { } }
    public bool IsSynchronized => false;
    public object SyncRoot => this;
    public int Count => 0;
    public bool IsFixedSize => false;
    public bool IsReadOnly => false;
    public int Add(object? value) => 0;
    public void Clear() { }
    public void CopyTo(Array array, int index) { }
    public bool Contains(object? value) => false;
    public int IndexOf(object? value) => -1;
    public void Insert(int index, object? value) { }
    public void Remove(object? value) { }
    public void RemoveAt(int index) { }
    public bool Contains(string name) => false;
    public int IndexOf(string name) => -1;
    public void RemoveAt(string name) { }
    IEnumerator IEnumerable.GetEnumerator() => Array.Empty<object>().GetEnumerator();
}

/// <summary>A reader over fixed rows; every value is a string or null (what the catalog gives).</summary>
public sealed class FakeAdoReader(List<object?[]> rows) : IDataReader
{
    private int _position = -1;

    private object?[] Current => rows[Math.Max(0, Math.Min(_position, rows.Count - 1))];

    public bool Read() => ++_position < rows.Count;
    public int FieldCount => rows.Count > 0 ? rows[0].Length : 0;
    public object GetValue(int i) => Current[i] ?? DBNull.Value;
    public bool IsDBNull(int i) => Current[i] is null or DBNull;
    public void Close() { }
    public void Dispose() { }
    public DataTable GetSchemaTable() => throw new NotSupportedException();
    public bool NextResult() => false;
    public int Depth => 0;
    public bool IsClosed => false;
    public int RecordsAffected => -1;
    public string GetName(int i) => $"col{i}";
    public int GetOrdinal(string name) => 0;
    public string GetDataTypeName(int i) => "text";
    public Type GetFieldType(int i) => typeof(string);
    public int GetValues(object[] values)
    {
        var n = Math.Min(values.Length, FieldCount);
        for (var i = 0; i < n; i++)
        {
            values[i] = GetValue(i);
        }
        return n;
    }
    public bool GetBoolean(int i) => Convert.ToBoolean(GetValue(i));
    public byte GetByte(int i) => Convert.ToByte(GetValue(i));
    public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferOffset, int length) => 0;
    public char GetChar(int i) => Convert.ToChar(GetValue(i));
    public long GetChars(int i, long fieldOffset, char[]? buffer, int bufferOffset, int length) => 0;
    public IDataReader GetData(int i) => throw new NotSupportedException();
    public DateTime GetDateTime(int i) => throw new NotSupportedException();
    public decimal GetDecimal(int i) => throw new NotSupportedException();
    public double GetDouble(int i) => Convert.ToDouble(GetValue(i));
    public float GetFloat(int i) => Convert.ToSingle(GetValue(i));
    public Guid GetGuid(int i) => throw new NotSupportedException();
    public short GetInt16(int i) => Convert.ToInt16(GetValue(i));
    public int GetInt32(int i) => Convert.ToInt32(GetValue(i));
    public long GetInt64(int i) => Convert.ToInt64(GetValue(i));
    public string GetString(int i) => GetValue(i).ToString() ?? "";
    public object this[int i] => GetValue(i);
    public object this[string name] => GetValue(GetOrdinal(name));
}
