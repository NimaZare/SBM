using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Reflection;

namespace SingBoxManager.Infrastructure;

// Root-only management gate; child commands launched by the upgrader use its exclusive gate.
public static class UpgradeGate
{
    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(int fd, int operation);

    public static FileStream? Enter(bool exclusive)
    {
        if (!OperatingSystem.IsLinux()) throw new SbmException("Linux required.");
        if (!exclusive && Environment.GetEnvironmentVariable("SBM_UPGRADE_CHILD") == "1") return null;
        var paths = Layout.Server;
        SafeFiles.Folder(paths.Run);
        var file = Path.Combine(paths.Run, "upgrade-gate");
        SafeFiles.NoLinks(file);
        var handle = new FileStream(file, new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.ReadWrite,
            UnixCreateMode = SafeFiles.Private
        });
        if (Flock(handle.SafeFileHandle.DangerousGetHandle().ToInt32(), (exclusive ? 2 : 1) | 4) == 0) return handle;
        handle.Dispose();
        throw new SbmException("Another management operation or upgrade is running. Retry shortly.");
    }
}

public static class Upgrader
{
    private const string Target = "/usr/local/bin/sbm";
    private const int MaxPackage = 256 * 1024 * 1024;
    private static readonly UnixFileMode Executable = SafeFiles.Private | UnixFileMode.UserExecute;

    private static string RunCli(string file, int seconds, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = "/" };
        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
        info.Environment["HOME"] = "/root";
        info.Environment["LANG"] = "C.UTF-8";
        info.Environment["SBM_UPGRADE_CHILD"] = "1";
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new SbmException("Unable to run upgrade check.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { Task.WhenAll(process.WaitForExitAsync(), stdout, stderr).WaitAsync(TimeSpan.FromSeconds(seconds)).GetAwaiter().GetResult(); }
        catch (TimeoutException) { if (!process.HasExited) { process.Kill(true); process.WaitForExit(); } throw new SbmException("Upgrade command timed out."); }
        if (process.ExitCode != 0) throw new SbmException("Upgrade command failed: " + string.Join(" ", args));
        return stdout.Result.Trim();
    }

    // Only expected release files are accepted; never execute an installer from a ZIP.
    public static (Version Version, byte[] Binary) ReadRelease(string package, string checksum, Version current)
    {
        LocalFiles.CheckParents(package);
        LocalFiles.Check(package, managed: false, directory: false);
        using var stream = File.OpenRead(package);
        if (stream.Length is <= 0 or > MaxPackage) throw new SbmException("Invalid release ZIP size.");
        var digest = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (checksum.Length != 64 || !checksum.All(char.IsAsciiHexDigit) || !digest.Equals(checksum, StringComparison.OrdinalIgnoreCase))
            throw new SbmException("Release checksum mismatch.");
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "sbm", "VERSION", "SHA256SUMS", "install.sh", "LICENSE.txt", "ThirdPartyNotices.txt" };
        if (archive.Entries.Count != allowed.Count || !archive.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal).SetEquals(allowed))
            throw new SbmException("Not a valid SBM release ZIP.");
        byte[] Read(string name, int maximum)
        {
            var entry = archive.GetEntry(name)!;
            if (entry.Length <= 0 || entry.Length > maximum) throw new SbmException("Invalid release entry.");
            using var input = entry.Open();
            var data = new byte[(int)entry.Length];
            input.ReadExactly(data);
            if (input.ReadByte() != -1) throw new SbmException("Invalid release entry length.");
            return data;
        }
        var versionText = Encoding.UTF8.GetString(Read("VERSION", 80)).Trim();
        if (!Version.TryParse(versionText, out var version) || version.Build < 0 || version.Revision >= 0 || version <= current)
            throw new SbmException("Only a newer stable release can be installed.");
        var binary = Read("sbm", MaxPackage);
        if (!binary.AsSpan().StartsWith(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' }))
            throw new SbmException("Expected a Linux executable.");
        var inner = Encoding.UTF8.GetString(Read("SHA256SUMS", 256)).Trim();
        if (inner != Convert.ToHexStringLower(SHA256.HashData(binary)) + "  sbm")
            throw new SbmException("Executable checksum mismatch.");
        return (version, binary);
    }

    public static void Run(string? package)
    {
        Installer.RequireHost();
        if (Environment.ProcessPath != Target || !File.Exists(Layout.Server.Database))
            throw new SbmException("Use the installed SBM on an initialized server.");
        if (string.IsNullOrWhiteSpace(package))
        {
            Console.Write("Trusted release ZIP path: ");
            package = Console.ReadLine();
        }
        if (string.IsNullOrWhiteSpace(package)) throw new SbmException("A release ZIP is required.");
        package = Path.GetFullPath(package);
        if (!File.Exists(package)) throw new SbmException("Release ZIP not found. Upload it and its checksum first.");
        var sidecar = package + ".sha256";
        LocalFiles.CheckParents(sidecar);
        LocalFiles.Check(sidecar, managed: false, directory: false);
        if (!File.Exists(sidecar) || new FileInfo(sidecar).Length > 1024) throw new SbmException("Place the trusted .zip.sha256 file beside the ZIP.");
        var fields = File.ReadAllText(sidecar).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 2 || fields[1] != Path.GetFileName(package)) throw new SbmException("Invalid release checksum file.");
        var assembly = Assembly.GetEntryAssembly()!.GetName().Version!;
        var release = ReadRelease(package, fields[0], new Version(assembly.Major, assembly.Minor, assembly.Build));
        using var gate = UpgradeGate.Enter(true);
        var paths = Layout.Server;
        var runner = new ProcessRunner();
        var backup = Path.Combine("/root", "sbm-upgrade-" + Guid.NewGuid().ToString("N"));
        SafeFiles.Folder(backup);
        var candidate = Path.Combine(backup, "candidate");
        SafeFiles.Write(candidate, release.Binary, Executable);
        var actual = RunCli(candidate, 30, "--version").Split('+')[0];
        if (actual != release.Version.ToString()) throw new SbmException("Release version does not match executable.");
        var timerPaused = false;
        var swapped = false;
        try
        {
            runner.Run("/usr/bin/systemctl", 30, "is-active", "--quiet", "sbm-reconcile.timer");
            timerPaused = true;
            runner.Run("/usr/bin/systemctl", 30, "stop", "sbm-reconcile.timer");
            RunCli(Target, 180, "doctor");
            // Close SQLite before copying the physical rollback snapshot.
            using (var operation = paths.Acquire())
            using (var vault = new Vault(paths))
            using (var store = new SqliteStore(paths, vault))
            {
                var state = store.Load() ?? throw new SbmException("No initialized state.");
                var pass = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                var encrypted = new Backups(paths).Create(state, pass);
                SafeFiles.Write(Path.Combine(backup, "backup-passphrase"), pass);
                SafeFiles.Write(Path.Combine(backup, "backup-location"), encrypted);
            }
            foreach (var name in new[] { "sbm.db", "sbm.db-wal", "sbm.db-shm" })
            {
                var original = Path.Combine(paths.Data, name);
                if (File.Exists(original)) SafeFiles.Write(Path.Combine(backup, name), File.ReadAllBytes(original));
            }
            SafeFiles.Write(Path.Combine(backup, "master.key"), File.ReadAllBytes(paths.Key));
            SafeFiles.Write(Path.Combine(backup, "previous-sbm"), File.ReadAllBytes(Target), Executable);
            foreach (var unit in new[] { "sbm-reconcile.service", "sbm-reconcile.timer" })
            {
                var oldUnit = Path.Combine("/etc/systemd/system", unit);
                SafeFiles.NoLinks(oldUnit);
                SafeFiles.Write(Path.Combine(backup, unit), File.ReadAllBytes(oldUnit));
            }
            swapped = true;
            SafeFiles.Write(Target, release.Binary, Executable);
            RunCli(Target, 900, "upgrade-apply");
            Console.WriteLine(RunCli(Target, 180, "status"));
            runner.Run("/usr/bin/systemctl", 30, "start", "sbm-reconcile.timer");
            timerPaused = false;
            swapped = false;
            Console.WriteLine("Upgrade complete: " + release.Version + ". Recovery snapshot: " + backup);
        }
        catch
        {
            if (swapped)
            {
                try
                {
                    using (var operation = paths.Acquire())
                    {
                        foreach (var name in new[] { "sbm.db-wal", "sbm.db-shm", "sbm.db-journal", "sbm.db" })
                        {
                            var saved = Path.Combine(backup, name);
                            var target = Path.Combine(paths.Data, name);
                            if (File.Exists(saved)) SafeFiles.Write(target, File.ReadAllBytes(saved));
                            else File.Delete(target);
                        }
                        SafeFiles.Write(paths.Key, File.ReadAllBytes(Path.Combine(backup, "master.key")));
                        SafeFiles.Write(Target, File.ReadAllBytes(Path.Combine(backup, "previous-sbm")), Executable);
                        foreach (var unit in new[] { "sbm-reconcile.service", "sbm-reconcile.timer" })
                            SafeFiles.Write(Path.Combine("/etc/systemd/system", unit), File.ReadAllBytes(Path.Combine(backup, unit)),
                                SafeFiles.Private | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                    }
                    runner.Run("/usr/bin/systemctl", 30, "daemon-reload");
                    RunCli(Target, 900, "reconcile");
                    RunCli(Target, 180, "doctor");
                    Console.Error.WriteLine("Previous version restored.");
                }
                catch { throw new SbmException("Automatic rollback incomplete. Keep the recovery snapshot: " + backup); }
            }
            throw;
        }
        finally
        {
            if (timerPaused) runner.Run("/usr/bin/systemctl", 30, "start", "sbm-reconcile.timer");
            File.Delete(candidate);
        }
    }
}
