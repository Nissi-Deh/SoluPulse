using Microsoft.Data.Sqlite;
using SoluPulse.Storage;

namespace SoluPulse.Agent.Tests.Support;

/// <summary>Un dossier de données propre à un test, jamais %ProgramData%\SoluPulse.</summary>
internal sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        Directory.CreateDirectory(Path);
    }

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"solupulse-agent-test-{Guid.NewGuid():N}");

    public string DatabasePath => new AgentOptions { DataDirectory = Path }.DatabasePath;

    public async Task<SqliteDatabase> CreateDatabaseAsync()
    {
        var database = new SqliteDatabase(DatabasePath);
        await database.InitializeAsync();
        return database;
    }

    public void Dispose()
    {
        // Seulement les connexions de cette base : les autres tests tournent en parallèle.
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString()))
        {
            SqliteConnection.ClearPool(connection);
        }

        Directory.Delete(Path, recursive: true);
    }
}
