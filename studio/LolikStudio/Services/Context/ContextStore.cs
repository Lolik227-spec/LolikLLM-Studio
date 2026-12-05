using System.IO;
using Microsoft.Data.Sqlite;

namespace LolikStudio.Services.Context;

/// <summary>Injected connection factory; the context engine never hardcodes a database path.</summary>
public interface IContextConnectionFactory
{
    SqliteConnection Create();
}

/// <summary>Factory over <c>studio.db</c> (WAL) with the same pragmas as the chat repository.</summary>
public sealed class SqliteContextConnectionFactory : IContextConnectionFactory
{
    private readonly string _connectionString;

    public SqliteContextConnectionFactory(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A SQLite connection string is required.", nameof(connectionString));
        _connectionString = connectionString;
    }

    public SqliteConnection Create() => new(_connectionString);

    /// <summary>Default location matches the studio chat database (studio.db, WAL).</summary>
    public static string DefaultDbPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LolikLLM", "studio.db");

    public static string DefaultConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = DefaultDbPath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared,
        Pooling = true,
        DefaultTimeout = 5
    }.ToString();

    public static SqliteContextConnectionFactory CreateDefault() =>
        new(DefaultConnectionString);

    /// <summary>Convenience for tests / callers that only have a file path.</summary>
    public static SqliteContextConnectionFactory FromPath(string path) =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString());
}

internal static class ContextDb
{
    public static async Task<SqliteConnection> OpenAsync(
        IContextConnectionFactory factory,
        CancellationToken ct = default)
    {
        var con = factory.Create();
        await con.OpenAsync(ct);
        using var cmd = con.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
        await cmd.ExecuteNonQueryAsync(ct);
        return con;
    }

    public static async Task ExecAsync(SqliteConnection con, string sql, CancellationToken ct = default)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
