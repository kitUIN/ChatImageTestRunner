using Microsoft.Data.Sqlite;
using Runner.Core;
using Serilog;
using Serilog.Core;

namespace Runner.Storage;

// Each transition replaces one snapshot atomically. Assigned attempts survive a
// controller restart, so a second worker never inherits a live session.
public sealed class JobStore : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly Logger logger;
    private readonly Lock gate = new();
    private readonly Queue<string> messages = new();
    private readonly FileStream owner;

    public JobStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        owner = new FileStream(Path.Combine(dataDir, ".runner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        logger = new LoggerConfiguration().WriteTo.File(Path.Combine(dataDir, "logs", "runner-.log"),
            rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14).CreateLogger();
        connection = Open(dataDir, false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS jobs (id TEXT PRIMARY KEY, snapshot TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    private static SqliteConnection Open(string dir, bool readOnly)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dir, "runner.db"), Pooling = false,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate
        }.ToString());
        db.Open();
        return db;
    }

    public void Write(Job job) => WriteRange([job]);

    public void WriteRange(IEnumerable<Job> jobs)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO jobs (id, snapshot) VALUES ($id, $snapshot)
                ON CONFLICT(id) DO UPDATE SET snapshot = excluded.snapshot;
                """;
            var id = command.Parameters.Add("$id", SqliteType.Text);
            var snapshot = command.Parameters.Add("$snapshot", SqliteType.Text);
            foreach (var job in jobs)
            {
                id.Value = job.View.Id;
                snapshot.Value = Protocol.Encode(job);
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    public static IReadOnlyList<Job> Read(string dataDir)
    {
        if (!File.Exists(Path.Combine(dataDir, "runner.db"))) return [];
        using var db = Open(dataDir, true);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT snapshot FROM jobs ORDER BY rowid DESC";
        using var reader = command.ExecuteReader();
        var result = new List<Job>();
        while (reader.Read()) result.Add(Protocol.Decode<Job>(reader.GetString(0)));
        return result;
    }

    public IReadOnlyList<string> Logs
    {
        get { lock (gate) return messages.Reverse().ToArray(); }
    }

    public void Log(string message)
    {
        lock (gate)
        {
            logger.Information("{Message}", message);
            messages.Enqueue($"{DateTime.Now:HH:mm:ss}  {message}");
            if (messages.Count > 300) messages.Dequeue();
        }
    }

    public void Dispose()
    {
        connection.Dispose();
        logger.Dispose();
        owner.Dispose();
    }
}
