using SingBoxManager.Domain;
using SingBoxManager.Application;
using SingBoxManager.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SingBoxManager.IntegrationTests;

public sealed partial class ManagerTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private const string Host = "sbm.example.org";
    private readonly Clock clock = new();
    private readonly string root = Directory.CreateTempSubdirectory("sbm-").FullName;
    private readonly Layout paths;
    private readonly Vault vault;
    private readonly FileStream operation;
    private readonly SqliteStore store;
    private readonly SandboxDriver driver = new();
    private readonly FileRuntime runtime;
    private readonly Manager manager;
    private readonly string pass = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    public ManagerTests()
    {
        paths = Layout.Local(root);
        operation = paths.Acquire();
        vault = new Vault(paths);
        store = new SqliteStore(paths, vault);
        runtime = new FileRuntime(paths, driver);
        manager = new Manager(store, runtime, new Exports(paths), new Backups(paths), clock);
        manager.Install(Host, "nima");
    }

    public void Dispose()
    {
        store.Dispose();
        vault.Dispose();
        operation.Dispose();
        Directory.Delete(root, true);
    }

    [Fact]
    public void RepeatedInstallPreservesUsersAndCredentials()
    {
        var initial = manager.State.Find("nima");
        manager.Install(Host, "another");
        Assert.Equal(initial, Assert.Single(manager.State.Users));
        Assert.Equal(1, driver.Restarts);
        Assert.Throws<SbmException>(() => manager.Install("new.example.org", "another"));
    }

    [Fact]
    public void BatchUsesOneCoreRestartAndNoCaddyRestart()
    {
        var initial = manager.State.Find("nima");
        manager.Add(["john", "alex"], 10);
        Assert.Equal(2, driver.Restarts);
        Assert.Equal(1, driver.WebRestarts);
        Assert.Equal(initial, manager.State.Find("nima"));
        using var doc = JsonDocument.Parse(File.ReadAllText(paths.Core));
        Assert.All(doc.RootElement.GetProperty("inbounds").EnumerateArray(),
            inbound => Assert.Equal(3, inbound.GetProperty("users").GetArrayLength()));
        manager.Doctor();
    }

    [Fact]
    public void EveryUserReceivesOnlyOwnJsonAndLinks()
    {
        manager.Add(["second"], null);
        foreach (var user in manager.State.Users)
        {
            var other = manager.State.Users.Single(u => u.Name != user.Name);
            var dir = manager.Export(user.Name);
            Assert.Single(Directory.GetFiles(dir));
            var links = string.Join("\n", Profiles.Links(manager.State.Domain, user));
            var json = File.ReadAllText(Path.Join(dir, "sing-box.json"));
            foreach (var payload in new[] { links, json })
            {
                Assert.Contains(user.Uuid.ToString(), payload);
                Assert.Contains(user.Password, payload);
                Assert.DoesNotContain(other.Uuid.ToString(), payload);
                Assert.DoesNotContain(other.Password, payload);
            }
        }
    }

    [Fact]
    public void ReconcileRefreshesLegacyExportsWithoutChangingCredentialsOrServices()
    {
        manager.Add(["second"], null);
        manager.Add(["disabled"], null);
        manager.Edit("disable", "disabled");
        var state = manager.State;
        var core = File.ReadAllBytes(paths.Core);
        var caddy = File.ReadAllBytes(paths.Caddy);
        var compose = File.ReadAllBytes(paths.Compose);
        var restarts = driver.Restarts;
        var webRestarts = driver.WebRestarts;
        var oldLinks = new Dictionary<string, string[]>();
        foreach (var user in state.Live(clock.Now).Users)
        {
            var folder = Path.Combine(paths.Exports, user.Name);
            oldLinks[user.Name] = Profiles.Links(state.Domain, user);
            File.WriteAllText(Path.Combine(folder, "v2rayn.txt"), Profiles.V2rayN(state.Domain, user));
            File.WriteAllText(Path.Combine(folder, "sing-box.json"),
                """{"inbounds":[{"type":"mixed","tag":"local-in","listen":"127.0.0.1","listen_port":2080}]}""");
        }
        manager.Reconcile();
        Assert.Equal(state.Users, manager.State.Users);
        Assert.Equal(state.Domain, manager.State.Domain);
        Assert.Equal(restarts, driver.Restarts);
        Assert.Equal(webRestarts, driver.WebRestarts);
        Assert.Equal(core, File.ReadAllBytes(paths.Core));
        Assert.Equal(caddy, File.ReadAllBytes(paths.Caddy));
        Assert.Equal(compose, File.ReadAllBytes(paths.Compose));
        Assert.False(Directory.Exists(Path.Combine(paths.Exports, "disabled")));
        foreach (var user in state.Live(clock.Now).Users)
        {
            var folder = Path.Combine(paths.Exports, user.Name);
            Assert.Equal(oldLinks[user.Name], Profiles.Links(state.Domain, user));
            Assert.False(File.Exists(Path.Combine(folder, "v2rayn.txt")));
            Assert.Equal(Profiles.Client(state.Domain, user), File.ReadAllText(Path.Combine(folder, "sing-box.json")));
        }
    }

    [Fact]
    public void DisableEnableRemovePreserveOtherUser()
    {
        manager.Add(["other"], 1);
        var other = manager.State.Find("other");
        var main = manager.State.Find("nima");
        var dir = manager.Export("other");
        manager.Edit("disable", "other");
        Assert.False(Directory.Exists(dir));
        Assert.DoesNotContain(other.Password, File.ReadAllText(paths.Core));
        Assert.Throws<SbmException>(() => manager.Export("other"));
        manager.Edit("enable", "other");
        Assert.Contains(other.Password, File.ReadAllText(paths.Core));
        manager.Edit("remove", "other");
        Assert.Equal(main, Assert.Single(manager.State.Users));
        Assert.False(Directory.Exists(dir));
        manager.Edit("remove", "nima");
        Assert.Empty(manager.State.Users);
        Assert.DoesNotContain(main.Password, File.ReadAllText(paths.Core));
    }

    [Fact]
    public void NoRestartOnMetadataOnlyChangeOrRepeatedReconciliation()
    {
        manager.Add(["other"], 1);
        manager.Edit("renew", "other", 1);
        clock.Now = clock.Now.AddDays(1);
        manager.Reconcile();
        Assert.Equal(2, driver.Restarts);
        clock.Now = clock.Now.AddDays(1);
        manager.Reconcile();
        manager.Reconcile();
        Assert.Equal(3, driver.Restarts);
        Assert.DoesNotContain("other", File.ReadAllText(paths.Core));
        Assert.False(Directory.Exists(Path.Join(paths.Exports, "other")));
        Assert.Throws<SbmException>(() => manager.Export("other"));
        manager.Edit("renew", "other", 10);
        Assert.Contains("other", File.ReadAllText(paths.Core));
    }

    [Fact]
    public void DuplicateBatchCannotPartiallyCommit()
    {
        Assert.Throws<SbmException>(() => manager.Add(["new", "nima"], 20));
        Assert.Single(manager.State.Users);
        Assert.Equal(1, driver.Restarts);
    }

    [Fact]
    public void ValidationFailureLeavesServiceAndFilesUntouched()
    {
        var original = File.ReadAllBytes(paths.Core);
        driver.FailValidation = true;
        Assert.Throws<SbmException>(() => manager.Add(["bad"], 14));
        Assert.Equal(original, File.ReadAllBytes(paths.Core));
        Assert.False(runtime.Pending);
        Assert.Single(manager.State.Users);
        Assert.Equal(1, driver.Restarts);
    }

    [Fact]
    public void FailedProbeRestoresPreviousConfigAndDatabase()
    {
        var original = File.ReadAllText(paths.Core);
        driver.FailNext = true;
        Assert.Throws<SbmException>(() => manager.Add(["rollback"], null));
        Assert.Equal(original, File.ReadAllText(paths.Core));
        Assert.False(runtime.Pending);
        Assert.Single(manager.State.Users);
        Assert.Equal(3, driver.Restarts);
        Assert.Equal(1, driver.WebRestarts);
        Assert.Contains("failed", manager.Logs().First());
        manager.Doctor();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrashRecoveryFollowsLastCommittedDatabase(bool commit)
    {
        var candidate = new Snapshot(Host, [User.Create("replacement", null, clock.Now)]);
        runtime.Stage(candidate, true);
        runtime.Activate();
        if (commit) store.Save(candidate, "restore");
        var fresh = new Manager(store, new FileRuntime(paths, driver), new Exports(paths), new Backups(paths), clock);
        fresh.Recover();
        Assert.Equal(commit ? "replacement" : "nima", Assert.Single(fresh.State.Users).Name);
        Assert.Equal(Profiles.Server(fresh.State), File.ReadAllText(paths.Core));
        Assert.False(runtime.Pending);
    }

    [Fact]
    public void FailedRollbackKeepsJournalUntilSuccessfulRecovery()
    {
        runtime.Stage(manager.State, true);
        driver.FailNext = true;
        Assert.Throws<SbmException>(() => manager.Recover());
        Assert.True(runtime.Pending);
        manager.Recover();
        Assert.False(runtime.Pending);
    }

    private static byte[] ReadSharedBytes(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    [Fact]
    public void SecretFilesArePrivateAndStoreAndLogsHaveNoPlainCredentials()
    {
        var user = manager.State.Find("nima");
        var dir = manager.Export("nima");
        var logs = string.Join("\n", manager.Logs());
        var wal = paths.Database + "-wal";
        var pendingPages = File.Exists(wal) ? ReadSharedBytes(wal) : [];
        store.Dispose();

        var database = File.ReadAllBytes(paths.Database);
        Assert.True(database.AsSpan().IndexOf(Encoding.UTF8.GetBytes(user.Name)) >= 0, "Expected a saved user record.");
        Assert.True(logs.Contains("export", StringComparison.Ordinal), "Expected an export audit record.");

        void CheckForSecrets(ReadOnlySpan<byte> bytes)
        {
            Assert.True(bytes.IndexOf(Encoding.UTF8.GetBytes(user.Password)) < 0, "Plain Trojan password found.");
            Assert.True(bytes.IndexOf(Encoding.UTF8.GetBytes(user.Uuid.ToString())) < 0, "Plain VLESS UUID found.");
        }

        CheckForSecrets(Encoding.UTF8.GetBytes(logs));
        CheckForSecrets(pendingPages);
        CheckForSecrets(database);
        foreach (var path in Directory.EnumerateFiles(paths.Data, "sbm.db-*"))
            CheckForSecrets(File.ReadAllBytes(path));

        if (!OperatingSystem.IsWindows())
        {
            foreach (var f in Directory.GetFiles(dir).Concat([paths.Key, paths.Core, paths.Database]))
                Assert.Equal(SafeFiles.Private, File.GetUnixFileMode(f));
        }
    }

    [Fact]
    public void AuthenticatedEncryptionRejectsTamperingAndCrossUserSwaps()
    {
        var data = vault.Seal("value", "alice");
        Assert.NotEqual(data, vault.Seal("value", "alice"));
        Assert.Equal("value", vault.Open(data, "alice"));
        Assert.ThrowsAny<CryptographicException>(() => vault.Open(data, "bob"));
        data[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => vault.Open(data, "alice"));
    }

    [Fact]
    public void EncryptedBackupRestoresAccountsDomainAndExports()
    {
        manager.Add(["extra"], 10);
        var state = manager.State;
        var file = manager.Backup(pass);
        Assert.DoesNotContain(state.Users[0].Password, Encoding.Latin1.GetString(File.ReadAllBytes(file)));
        manager.SetDomain("changed.example.org");
        manager.Edit("remove", "extra");
        manager.Restore(file, pass);
        Assert.Equal(state.Domain, manager.State.Domain);
        Assert.Equal(state.Users, manager.State.Users);
        Assert.Contains(Host, File.ReadAllText(Path.Join(manager.Export("extra"), "sing-box.json")));
        manager.Doctor();
    }

    [Fact]
    public void InvalidBackupCannotMutateState()
    {
        Assert.Throws<SbmException>(() => manager.Backup("short"));
        var file = manager.Backup(pass);
        Assert.ThrowsAny<CryptographicException>(() => manager.Restore(file, pass + "x"));
        var bytes = File.ReadAllBytes(file);
        bytes[^1] ^= 1;
        File.WriteAllBytes(file, bytes);
        Assert.ThrowsAny<CryptographicException>(() => manager.Restore(file, pass));
        Assert.Equal(1, driver.Restarts);
    }

    [Fact]
    public void MissingMasterKeyNeverReinitializesDatabase()
    {
        File.Delete(paths.Key);
        Assert.Throws<SbmException>(() => new Vault(paths));
        Assert.False(File.Exists(paths.Key));
    }

    [Fact]
    public void ExclusiveLockPreventsOverlappingChanges() =>
        Assert.Throws<SbmException>(() => paths.Acquire());

    [Fact]
    public void DriftIsDetectedAndRepaired()
    {
        File.WriteAllText(paths.Core, "{}");
        Assert.Throws<SbmException>(() => manager.Doctor());
        manager.Reconcile();
        manager.Doctor();
        Assert.Equal(2, driver.Restarts);
    }
}
