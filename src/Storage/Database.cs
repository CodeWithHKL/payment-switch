using Microsoft.Data.Sqlite;

namespace Storage;

/// <summary>
/// One SQLite connection behind a lock. SQLite allows a single writer anyway, so
/// serialising here keeps every transaction simple: read, decide, write, commit.
/// </summary>
public sealed class Database : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly Lock _gate = new();

    public Database(string path, string schema = "")
    {
        _connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _connection.Open();

        // FULL makes a commit wait for the disk, so an answer we have sent is never forgotten.
        Execute("PRAGMA journal_mode = WAL");
        Execute("PRAGMA synchronous = FULL");
        if (schema.Length > 0) Execute(schema);
    }

    /// <summary>Runs <paramref name="work"/> in one transaction. An exception rolls it all back.</summary>
    public T Transaction<T>(Func<T> work)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            var result = work();
            transaction.Commit();
            return result;
        }
    }

    /// <summary>Arguments bind to $1, $2, ... in order.</summary>
    public int Execute(string sql, params object?[] args)
    {
        lock (_gate)
        {
            using var command = Prepare(sql, args);
            return command.ExecuteNonQuery();
        }
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params object?[] args)
    {
        lock (_gate)
        {
            using var command = Prepare(sql, args);
            using var reader = command.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read()) rows.Add(map(reader));
            return rows;
        }
    }

    private SqliteCommand Prepare(string sql, object?[] args)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < args.Length; i++)
            command.Parameters.AddWithValue($"${i + 1}", args[i] ?? DBNull.Value);
        return command;
    }

    public void Dispose() => _connection.Dispose();
}
