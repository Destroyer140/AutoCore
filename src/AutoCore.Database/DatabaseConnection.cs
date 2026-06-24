using Microsoft.EntityFrameworkCore;

namespace AutoCore.Database;

public static class DatabaseConnection
{
    public static bool IsSqlite(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            return false;

        var trimmed = connectionString.TrimStart();
        return trimmed.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("Filename=", StringComparison.OrdinalIgnoreCase);
    }

    public static void EnsureStorageReady(string connectionString)
    {
        if (!IsSqlite(connectionString))
            return;

        var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connectionString);
        var dataSource = builder.DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) || dataSource == ":memory:")
            return;

        var fullPath = Path.GetFullPath(dataSource);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
    }

    public static void Configure(DbContextOptionsBuilder options, string connectionString)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);

        if (IsSqlite(connectionString))
        {
            EnsureStorageReady(connectionString);
            options.UseSqlite(connectionString);
            return;
        }

        options.UseMySql(connectionString, ServerVersion.AutoDetect(connectionString));
    }
}