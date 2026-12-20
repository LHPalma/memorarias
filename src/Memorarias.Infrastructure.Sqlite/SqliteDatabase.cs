using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Memorarias.Infrastructure.Sqlite;

/// <summary>
/// Dono do arquivo SQLite. Toda mutação passa por <see cref="WriteAsync{T}"/>, que serializa o trabalho
/// numa única thread dedicada (writer único). Leituras abrem conexões próprias; o modo WAL permite as duas coisas.
/// </summary>
public sealed class SqliteDatabase : IDisposable
{
    private readonly string _connectionString;
    private readonly BlockingCollection<Action<SqliteConnection>> _queue = new();
    private readonly Thread _writerThread;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SqliteDatabase(string databasePath)
    {
        var fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            ForeignKeys = true,
            Pooling = false,
        }.ToString();

        _writerThread = new Thread(RunWriter) { IsBackground = true, Name = "memorarias-sqlite-writer" };
        _writerThread.Start();
        _ready.Task.GetAwaiter().GetResult();
    }

    public Task<T> WriteAsync<T>(Func<SqliteConnection, SqliteTransaction, T> work, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(connection =>
        {
            try
            {
                using var transaction = connection.BeginTransaction();
                var result = work(connection, transaction);
                transaction.Commit();
                completion.SetResult(result);
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        }, ct);
        return completion.Task;
    }

    public SqliteConnection OpenReader()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA query_only = ON;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private void RunWriter()
    {
        SqliteConnection? connection = null;
        try
        {
            connection = new SqliteConnection(_connectionString);
            connection.Open();
            Execute(connection, "PRAGMA journal_mode = WAL;");
            Execute(connection, "PRAGMA synchronous = NORMAL;");
            Execute(connection, "PRAGMA busy_timeout = 5000;");
            Migrate(connection);
            _ready.SetResult();
        }
        catch (Exception ex)
        {
            connection?.Dispose();
            _ready.SetException(ex);
            return;
        }

        using (connection)
        {
            foreach (var job in _queue.GetConsumingEnumerable())
                job(connection);
        }
    }

    private static void Migrate(SqliteConnection connection)
    {
        var current = Convert.ToInt32(Scalar(connection, "PRAGMA user_version;"));
        if (current > Schema.Migrations.Length)
            throw new InvalidOperationException(
                $"O banco está na versão {current}, mais nova que esta versão do programa ({Schema.Migrations.Length}).");

        for (var version = current; version < Schema.Migrations.Length; version++)
        {
            using var transaction = connection.BeginTransaction();
            Execute(connection, Schema.Migrations[version], transaction);
            Execute(connection, $"PRAGMA user_version = {version + 1};", transaction);
            transaction.Commit();
        }
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _writerThread.Join(TimeSpan.FromSeconds(5));
        _queue.Dispose();
    }
}
