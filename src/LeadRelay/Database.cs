using Microsoft.Data.Sqlite;

namespace LeadRelay;

public sealed class Database
{
    private readonly string _connectionString;

    public Database(string file)
    {
        var path = Path.GetFullPath(file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            DefaultTimeout = 5,
            Pooling = false
        }.ToString();
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    public void Initialize()
    {
        using var connection = Open();
        using var command = connection.Sql("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS leads (
                id TEXT PRIMARY KEY,
                email TEXT NOT NULL,
                source TEXT NOT NULL,
                snapshot TEXT NOT NULL,
                UNIQUE (email, source)
            ) STRICT;
            CREATE TABLE IF NOT EXISTS commands (
                key TEXT PRIMARY KEY,
                request TEXT NOT NULL,
                response TEXT NOT NULL
            ) STRICT;
            CREATE TABLE IF NOT EXISTS outbox (
                id TEXT PRIMARY KEY,
                lead_id TEXT NOT NULL REFERENCES leads(id),
                version INTEGER NOT NULL,
                payload TEXT NOT NULL,
                state TEXT NOT NULL CHECK (state IN ('pending','sending','sent','dead')),
                attempts INTEGER NOT NULL DEFAULT 0,
                due INTEGER NOT NULL,
                lease TEXT,
                delivered INTEGER,
                last_error TEXT,
                UNIQUE (lead_id, version)
            ) STRICT;
            CREATE INDEX IF NOT EXISTS work ON outbox(state, due);
            CREATE TABLE IF NOT EXISTS mock_inbox (
                id TEXT PRIMARY KEY,
                payload TEXT NOT NULL,
                calls INTEGER NOT NULL,
                accepted INTEGER
            ) STRICT;
            """);
        command.ExecuteNonQuery();
    }
}

internal static class Commands
{
    public static SqliteCommand Sql(this SqliteTransaction tx, string text,
        params (string Key, object? Value)[] parameters)
    {
        var command = tx.Connection!.Sql(text, parameters);
        command.Transaction = tx;
        return command;
    }

    public static SqliteCommand Sql(this SqliteConnection connection, string text,
        params (string Key, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = text;
        foreach (var (key, value) in parameters)
            command.Parameters.AddWithValue("$" + key, value ?? DBNull.Value);
        return command;
    }
}
