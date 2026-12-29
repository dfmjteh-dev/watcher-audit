using Microsoft.Data.Sqlite;
using Watcher.Server;
using Xunit;

public sealed class DbConcurrencyTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "watcher-concurrency-" + Guid.NewGuid().ToString("N") + ".db");
    private readonly Db _db;

    public DbConcurrencyTests()
    {
        _db = new Db(_path);
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TABLE concurrency_probe(id INTEGER PRIMARY KEY, value TEXT); INSERT INTO concurrency_probe VALUES(1,'before');";
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task LongQueryDoesNotBlockUnrelatedConnection()
    {
        using var slow = _db.Open();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        slow.CreateFunction("hold_read", () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); return 1; });
        var longQuery = Task.Factory.StartNew(() =>
        {
            using var q = slow.CreateCommand();
            q.CommandText = "SELECT hold_read() FROM concurrency_probe";
            return q.ExecuteScalar();
        }, TaskCreationOptions.LongRunning);
        bool independentReadFinished;
        Task<object?>? probe = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)), "Long SQL query did not start");
            probe = Task.Factory.StartNew(() =>
            {
                using var c = _db.Open();
                using var q = c.CreateCommand();
                q.CommandText = "SELECT COUNT(*) FROM users";
                return q.ExecuteScalar();
            }, TaskCreationOptions.LongRunning);
            independentReadFinished = await Task.WhenAny(probe, Task.Delay(1500)) == probe;
        }
        finally
        {
            release.Set();
            await longQuery;
            if (probe is not null) await probe;
        }
        Assert.True(independentReadFinished, "An unrelated read waited for the long SQL query");
    }

    [Fact]
    public async Task WalReaderDoesNotBlockWriterAndKeepsSnapshot()
    {
        using var reader = _db.Open();
        using var tx = reader.BeginTransaction(deferred: true);
        string? Read()
        {
            using var q = reader.CreateCommand();
            q.Transaction = tx;
            q.CommandText = "SELECT value FROM concurrency_probe WHERE id=1";
            return q.ExecuteScalar() as string;
        }
        Assert.Equal("before", Read());
        await Task.Factory.StartNew(() =>
        {
            using var c = _db.Open();
            using var q = c.CreateCommand();
            q.CommandTimeout = 1;
            q.CommandText = "UPDATE concurrency_probe SET value='after' WHERE id=1";
            Assert.Equal(1, q.ExecuteNonQuery());
        }, TaskCreationOptions.LongRunning);
        Assert.Equal("before", Read());
        tx.Commit();
        using var fresh = _db.Open();
        using var check = fresh.CreateCommand();
        check.CommandText = "SELECT value FROM concurrency_probe WHERE id=1";
        Assert.Equal("after", check.ExecuteScalar());
    }

    [Fact]
    public void MigrationAndBackupCanRunWithActiveReader()
    {
        using var reader = _db.Open();
        using var tx = reader.BeginTransaction(deferred: true);
        using var query = reader.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT value FROM concurrency_probe";
        Assert.Equal("before", query.ExecuteScalar());

        using var writer = _db.Open();
        var version = Db.Migrations.Count;
        var migration = new DbMigration(version + 1, "probe", connection =>
        {
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE concurrency_probe SET value='after'";
            update.ExecuteNonQuery();
        });
        DbMigrations.Apply(writer, [.. Db.Migrations, migration], _path);
        Assert.Equal("before", query.ExecuteScalar());
        tx.Commit();
        query.Transaction = null;
        Assert.Equal("after", query.ExecuteScalar());

        using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = $"{_path}.v{version}.bak",
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        backup.Open();
        using var check = backup.CreateCommand();
        check.CommandText = "SELECT value FROM concurrency_probe";
        Assert.Equal("before", check.ExecuteScalar());
    }

    public void Dispose()
    {
        using var pool = _db.Open();
        SqliteConnection.ClearPool(pool);
        pool.Close();
        File.Delete($"{_path}.v{Db.Migrations.Count}.bak");
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_path + suffix);
    }
}
