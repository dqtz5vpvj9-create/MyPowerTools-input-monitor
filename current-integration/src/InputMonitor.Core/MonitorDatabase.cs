using Microsoft.Data.Sqlite;

namespace InputMonitor.Core;

public sealed class MonitorDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _gate = new();
    private bool _disposed;

    public string? RecoveryNotice { get; private set; }

    internal static MonitorDatabase OpenHistory(string directory)
    {
        const string original = "input-monitor.db";
        const string prefix = "input-monitor.recovered-";
        var generation = Directory.EnumerateFiles(directory, prefix + "*.db")
            .Select(path => Path.GetFileNameWithoutExtension(path)[prefix.Length..])
            .Select(suffix => int.TryParse(suffix, out var value) ? value : 0)
            .DefaultIfEmpty(0).Max();
        string Name(int index) => index == 0 ? original : $"{prefix}{index}.db";
        var path = Path.Combine(directory, Name(generation));
        MonitorDatabase database;
        try { database = new MonitorDatabase(path); }
        catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26)
        {
            // Preserve the primary file and every journal together for offline recovery.
            // Ordinary lock, permission and disk errors must keep using the same store.
            generation = checked(generation + 1);
            database = new MonitorDatabase(Path.Combine(directory, Name(generation)));
        }
        if (generation > 0)
            database.RecoveryNotice = $"历史数据库 {Name(generation - 1)} 已保留。当前使用 {Name(generation)}。";
        return database;
    }

    public MonitorDatabase(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 2
        }.ToString());
        try
        {
            _connection.Open();
            Execute("PRAGMA journal_mode=WAL;");
            Execute("PRAGMA synchronous=NORMAL;");
            Migrate();
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    public void Execute(string sql)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    public void InTransaction(Action body)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            try
            {
                body();
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
    }

    public SqliteCommand CreateCommand()
    {
        var command = _connection.CreateCommand();
        return command;
    }

    public void Run(Action<SqliteConnection> body)
    {
        lock (_gate)
        {
            body(_connection);
        }
    }

    public T Run<T>(Func<SqliteConnection, T> body)
    {
        lock (_gate)
        {
            return body(_connection);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _connection.Dispose();
        }
    }

    private void AddColumnIfMissing(string table, string column, string definition)
    {
        lock (_gate)
        {
            using var probe = _connection.CreateCommand();
            probe.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $name;";
            probe.Parameters.AddWithValue("$name", column);
            if (Convert.ToInt64(probe.ExecuteScalar()) > 0)
            {
                return;
            }
        }

        Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition};");
    }

    private void Migrate()
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                kind TEXT NOT NULL,
                ts REAL NOT NULL,
                x REAL,
                y REAL,
                key_code INTEGER,
                key_bucket TEXT,
                characters TEXT,
                modifiers INTEGER DEFAULT 0,
                scroll_delta INTEGER DEFAULT 0,
                is_auto_repeat INTEGER DEFAULT 0
            );
            """);
        AddColumnIfMissing("events", "key_bucket", "TEXT");
        Execute("CREATE INDEX IF NOT EXISTS idx_events_ts ON events(ts);");
        Execute("CREATE INDEX IF NOT EXISTS idx_events_kind_ts ON events(kind, ts);");
        Execute("""
            CREATE TABLE IF NOT EXISTS track_points (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts REAL NOT NULL,
                x REAL NOT NULL,
                y REAL NOT NULL,
                move_delta REAL DEFAULT 0
            );
            """);
        Execute("CREATE INDEX IF NOT EXISTS idx_track_ts ON track_points(ts);");
        Execute("""
            CREATE TABLE IF NOT EXISTS app_usage (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                bundle_id TEXT NOT NULL,
                app_name TEXT NOT NULL,
                window_title TEXT,
                category TEXT NOT NULL,
                start_ts REAL NOT NULL,
                end_ts REAL NOT NULL,
                duration REAL NOT NULL
            );
            """);
        Execute("CREATE INDEX IF NOT EXISTS idx_app_usage_start ON app_usage(start_ts);");
        Execute("""
            CREATE TABLE IF NOT EXISTS daily_stats (
                day TEXT PRIMARY KEY,
                key_count INTEGER DEFAULT 0,
                click_count INTEGER DEFAULT 0,
                scroll_count INTEGER DEFAULT 0,
                key_duration_ms INTEGER DEFAULT 0,
                move_distance REAL DEFAULT 0,
                active_input_seconds REAL DEFAULT 0,
                active_app_seconds REAL DEFAULT 0,
                updated_at REAL
            );
            """);
    }
}
