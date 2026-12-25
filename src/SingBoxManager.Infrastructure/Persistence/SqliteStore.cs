using Microsoft.Data.Sqlite;
using System.Globalization;

namespace SingBoxManager.Infrastructure;

public sealed class SqliteStore : IStore, IDisposable
{
    private readonly SqliteConnection connection;
    private readonly Vault vault;

    public SqliteStore(Layout paths, Vault vault)
    {
        this.vault = vault;
        SafeFiles.NoLinks(paths.Database);
        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.Database, Pooling = false, ForeignKeys = true, DefaultTimeout = 5
        }.ToString());
        connection.Open();
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(paths.Database, SafeFiles.Private);
        using var query = connection.CreateCommand();
        query.CommandText = "PRAGMA user_version";
        if (Convert.ToInt64(query.ExecuteScalar()) > 1) throw new SbmException("Newer database version detected.");
        query.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            PRAGMA trusted_schema=OFF;
            PRAGMA secure_delete=ON;
            BEGIN IMMEDIATE;
            CREATE TABLE IF NOT EXISTS users (
                name TEXT PRIMARY KEY, uuid BLOB NOT NULL, password BLOB NOT NULL,
                enabled INTEGER NOT NULL CHECK(enabled IN (0,1)), expires TEXT,
                created TEXT NOT NULL, updated TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS audit (id INTEGER PRIMARY KEY, at TEXT NOT NULL, action TEXT NOT NULL, result TEXT NOT NULL);
            PRAGMA user_version=1;
            COMMIT;
            """;
        query.ExecuteNonQuery();
    }

    public Snapshot? Load()
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key='domain'";
        if (cmd.ExecuteScalar() is not string host)
        {
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM users) OR EXISTS(SELECT 1 FROM audit WHERE result='ok' AND action IN ('install','restore'))";
            if (Convert.ToInt64(cmd.ExecuteScalar()) != 0) throw new SbmException("Database settings are incomplete.");
            return null;
        }
        cmd.CommandText = "SELECT name,uuid,password,enabled,expires,created,updated FROM users ORDER BY name";
        using var reader = cmd.ExecuteReader();
        var users = new List<User>();
        DateTimeOffset Date(int i) => DateTimeOffset.ParseExact(reader.GetString(i), "O", CultureInfo.InvariantCulture).ToUniversalTime();
        while (reader.Read())
        {
            var n = reader.GetString(0);
            users.Add(new User(n, Guid.Parse(vault.Open((byte[])reader[1], n + "/vless")),
                vault.Open((byte[])reader[2], n + "/trojan"), reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : Date(4), Date(5), Date(6)));
        }
        return new Snapshot(host, users.ToArray()).Checked();
    }

    public void Save(Snapshot state, string operation)
    {
        state.Checked();
        using var transaction = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "DELETE FROM users; INSERT OR REPLACE INTO settings VALUES ('domain',$host);";
        cmd.Parameters.AddWithValue("$host", state.Domain);
        cmd.ExecuteNonQuery();
        cmd.CommandText = "INSERT INTO users VALUES ($n,$v,$p,$e,$x,$c,$u)";
        foreach (var user in state.Users)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$n", user.Name);
            cmd.Parameters.AddWithValue("$v", vault.Seal(user.Uuid.ToString(), user.Name + "/vless"));
            cmd.Parameters.AddWithValue("$p", vault.Seal(user.Password, user.Name + "/trojan"));
            cmd.Parameters.AddWithValue("$e", user.Enabled);
            cmd.Parameters.AddWithValue("$x", (object?)user.Expires?.ToString("O") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$c", user.Created.ToString("O"));
            cmd.Parameters.AddWithValue("$u", user.Updated.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        Record(operation, "ok", transaction);
        transaction.Commit();
    }

    public void Audit(string operation, string result) => Record(operation, result, null);
    private void Record(string action, string result, SqliteTransaction? transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "INSERT INTO audit(at,action,result) VALUES ($at,$op,$result)";
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$op", action);
        cmd.Parameters.AddWithValue("$result", result);
        cmd.ExecuteNonQuery();
    }

    public IEnumerable<string> History()
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT at,action,result FROM audit ORDER BY id DESC LIMIT 100";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) yield return $"{reader[0]}  {reader[1]}  {reader[2]}";
    }
    public void Dispose() => connection.Dispose();
}
