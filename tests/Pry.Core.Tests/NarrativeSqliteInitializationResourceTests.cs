using Microsoft.Data.Sqlite;
using Pry.Core.Memory;
using Pry.Core.Narrative.Storage;
using Xunit;

namespace Pry.Core.Tests;

public sealed class NarrativeSqliteInitializationResourceTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-narrative-init-" + Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(_root, "narrative.db");
    public ValueTask InitializeAsync() { Directory.CreateDirectory(_root); return ValueTask.CompletedTask; }
    public ValueTask DisposeAsync() { if (Directory.Exists(_root)) Directory.Delete(_root, true); return ValueTask.CompletedTask; }

    [Fact]
    public async Task Reinitializing_the_same_store_disposes_the_previous_connection_before_replacing_it()
    {
        var store = new NarrativeSqliteStore(DatabasePath);
        try
        {
            await store.InitializeAsync(TestContext.Current.CancellationToken);
            await store.InitializeAsync(TestContext.Current.CancellationToken);
        }
        finally { store.Dispose(); }
        AssertFileHasNoOpenHandles();
    }

    [Fact]
    public async Task Failed_schema_initialization_releases_the_locally_opened_connection()
    {
        await using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE schema_info(version INTEGER NOT NULL); INSERT INTO schema_info VALUES($version); CREATE TABLE character_instance(unexpected_column TEXT);";
            command.Parameters.AddWithValue("$version", MemoryDatabase.SchemaVersion);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        var store = new NarrativeSqliteStore(DatabasePath);
        try
        {
            var error = await Assert.ThrowsAsync<MemoryMigrationException>(() => store.InitializeAsync(TestContext.Current.CancellationToken));
            Assert.IsType<SqliteException>(error.InnerException);
        }
        finally { store.Dispose(); }
        AssertFileHasNoOpenHandles();
    }

    [Fact]
    public async Task Cancelled_reinitialization_does_not_retain_old_or_partial_connections()
    {
        var store = new NarrativeSqliteStore(DatabasePath);
        try
        {
            await store.InitializeAsync(TestContext.Current.CancellationToken);
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.InitializeAsync(cancellation.Token));
        }
        finally { store.Dispose(); }
        AssertFileHasNoOpenHandles();
    }

    private void AssertFileHasNoOpenHandles()
    {
        using var exclusive = new FileStream(DatabasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.Length > 0);
    }
}
