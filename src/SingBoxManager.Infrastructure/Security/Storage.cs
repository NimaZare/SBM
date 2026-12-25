namespace SingBoxManager.Infrastructure;

public sealed record Layout(string Data, string Config, string Keys, string Run)
{
    public static Layout Local(string root) => new(Path.Join(root, "data"), Path.Join(root, "config"),
        Path.Join(root, "keys"), Path.Join(root, "run"));
    public static Layout Server => new("/var/lib/sbm", "/opt/sbm", "/etc/sbm/secrets", "/run/sbm");
    public string Database => Path.Join(Data, "sbm.db");
    public string Key => Path.Join(Keys, "master.key");
    public string Exports => Path.Join(Data, "exports");
    public string Backups => Path.Join(Data, "backups");
    public string Journal => Path.Join(Data, "pending");
    public string Core => Path.Join(Config, "sing-box", "config.json");
    public string Caddy => Path.Join(Config, "caddy", "Caddyfile");
    public string Site => Path.Join(Config, "website", "index.html");
    public string Compose => Path.Join(Config, "compose.yaml");

    public FileStream Acquire()
    {
        foreach (var dir in new[] { Run, Data, Config, Keys }) LocalFiles.CheckParents(dir);
        SafeFiles.Folder(Run);
        var path = Path.Join(Run, "operation.lock");
        LocalFiles.Check(path, directory: false);
        FileStream handle;
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = SafeFiles.Private;
            handle = new FileStream(path, options);
        }
        catch (IOException) { throw new SbmException("Another operation is in progress."); }
        try
        {
            if (this == Server) SafeFiles.Folder("/etc/sbm");
            foreach (var dir in new[] { Data, Config, Keys, Backups, Exports }) SafeFiles.Folder(dir);
            foreach (var file in new[] { Core, Site, Caddy })
            {
                var parent = Path.GetDirectoryName(file)!;
                LocalFiles.Check(parent, directory: true);
                if (Directory.Exists(parent)) SafeFiles.Folder(parent);
            }
            foreach (var file in new[] { Database, Database + "-wal", Database + "-shm", Database + "-journal",
                     Journal, Core, Caddy, Site, Compose }) LocalFiles.PrivateFile(file);
            LocalFiles.Check(Key, directory: false);
            if ((!File.Exists(Database) || new FileInfo(Database).Length == 0) &&
                (File.Exists(Core) || File.Exists(Compose) || File.Exists(Journal) ||
                 Directory.EnumerateFileSystemEntries(Exports).Any()))
                throw new SbmException("Database missing or empty while runtime data exists. Restore the database before proceeding.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}

public static class SafeFiles
{
    public const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    public static void NoLinks(string path) => LocalFiles.Check(path);
    public static void Folder(string path)
    {
        LocalFiles.Check(path, directory: true);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else
        {
            Directory.CreateDirectory(path, Private | UnixFileMode.UserExecute);
            LocalFiles.Check(path, directory: true);
            if (File.GetUnixFileMode(path) != (Private | UnixFileMode.UserExecute))
                File.SetUnixFileMode(path, Private | UnixFileMode.UserExecute);
        }
    }
    public static bool Same(string file, string text)
    {
        LocalFiles.Check(file, directory: false);
        return File.Exists(file) && File.ReadAllText(file) == text;
    }
    public static void Write(string file, string value) => Write(file, Encoding.UTF8.GetBytes(value));
    public static void Write(string file, byte[] value, UnixFileMode mode = Private)
    {
        var parent = Path.GetDirectoryName(file)!;
        LocalFiles.CheckParents(file);
        if (!Directory.Exists(parent)) Folder(parent);
        LocalFiles.Check(parent, directory: true);
        LocalFiles.Check(file, directory: false);
        var tmp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = Private;
            using (var stream = new FileStream(tmp, options))
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(stream.SafeFileHandle, mode);
                stream.Write(value);
                stream.Flush(true);
            }
            File.Move(tmp, file, true);
        }
        finally { File.Delete(tmp); }
    }
}

public sealed class Vault : IDisposable
{
    private readonly byte[] key;
    public Vault(Layout paths)
    {
        SafeFiles.NoLinks(paths.Key);
        if (!File.Exists(paths.Key))
        {
            if (File.Exists(paths.Database)) throw new SbmException("Master key missing. Restore the key before opening this database.");
            var fresh = RandomNumberGenerator.GetBytes(32);
            try { SafeFiles.Write(paths.Key, fresh); }
            finally { CryptographicOperations.ZeroMemory(fresh); }
        }
        if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(paths.Key) != SafeFiles.Private)
            throw new SbmException("Unsafe master key permissions.");
        if (new FileInfo(paths.Key).Length != 32) throw new SbmException("Invalid master key.");
        key = File.ReadAllBytes(paths.Key);
    }
    public byte[] Seal(string value, string context)
    {
        var clear = Encoding.UTF8.GetBytes(value);
        try { return Encrypt(key, clear, context); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
    public string Open(byte[] payload, string context)
    {
        var clear = Decrypt(key, payload, context);
        try { return Encoding.UTF8.GetString(clear); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
    internal static byte[] Encrypt(byte[] key, byte[] value, string context)
    {
        var output = new byte[28 + value.Length];
        RandomNumberGenerator.Fill(output.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(output.AsSpan(0, 12), value, output.AsSpan(28), output.AsSpan(12, 16), Encoding.UTF8.GetBytes(context));
        return output;
    }
    internal static byte[] Decrypt(byte[] key, byte[] payload, string context)
    {
        if (payload.Length < 28) throw new CryptographicException();
        var plain = new byte[payload.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(payload.AsSpan(0, 12), payload.AsSpan(28), payload.AsSpan(12, 16), plain, Encoding.UTF8.GetBytes(context));
        return plain;
    }
    public void Dispose() => CryptographicOperations.ZeroMemory(key);
}

public sealed class Backups(Layout paths) : IBackup
{
    private const string Label = "SBM1";
    private const int MaxSize = 32 * 1024 * 1024;
    private const int HeaderSize = 48;
    private static byte[] Derive(string password, byte[] salt)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length is < 16 or > 1024)
            throw new SbmException("A backup passphrase of 16 to 1024 characters is required.");
        return Rfc2898DeriveBytes.Pbkdf2(password, salt, 600000, HashAlgorithmName.SHA256, 32);
    }

    public string Create(Snapshot state, string passphrase)
    {
        var file = Path.Join(paths.Backups, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.sbmb");
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Derive(passphrase, salt);
        byte[] data = [];
        try
        {
            data = JsonSerializer.SerializeToUtf8Bytes(state.Checked());
            if (data.Length > MaxSize - HeaderSize) throw new SbmException("Backup exceeds the restore limit.");
            var cipher = Vault.Encrypt(key, data, Label);
            SafeFiles.Write(file, [.. Encoding.ASCII.GetBytes(Label), .. salt, .. cipher]);
            return file;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(data);
        }
    }

    public Snapshot Read(string path, string passphrase)
    {
        LocalFiles.CheckParents(path);
        LocalFiles.Check(path, managed: false, directory: false);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var size = stream.Length;
        if (size is <= HeaderSize or > MaxSize) throw new SbmException("Invalid backup size.");
        var bytes = new byte[(int)size];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new SbmException("Backup changed while reading.");
        if (!bytes.AsSpan(0, 4).SequenceEqual("SBM1"u8)) throw new SbmException("Unknown backup format.");
        var key = Derive(passphrase, bytes[4..20]);
        try
        {
            var data = Vault.Decrypt(key, bytes[20..], Label);
            try { return (JsonSerializer.Deserialize<Snapshot>(data) ?? throw new JsonException()).Checked(); }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
