using Microsoft.Data.Sqlite;
using SingBoxManager.Application;
using SingBoxManager.Domain;
using SingBoxManager.Infrastructure;

namespace SingBoxManager.IntegrationTests;

public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Linux filesystem checks require Linux or WSL.";
    }
}

public sealed partial class ManagerTests
{
    private sealed class UnavailableExports : IExports
    {
        public void Sync(Snapshot live) => throw new IOException();
        public string Write(string domain, User user) => throw new IOException();
    }

    private Manager WithFailedExports() => new(store, runtime, new UnavailableExports(), new Backups(paths), clock);

    [Fact]
    public void ExportFailureAfterCommitCanRecoverWithoutAnotherRestart()
    {
        Assert.Throws<SbmException>(() => WithFailedExports().Add(["late"], 2));
        var committed = manager.State.Find("late");
        Assert.True(runtime.Pending);
        Assert.True(runtime.ExportsOnly);
        Assert.Throws<SbmException>(() => manager.Add(["other"], 1));
        Assert.Throws<IOException>(() => WithFailedExports().Recover());
        Assert.True(runtime.Pending);
        var fresh = new Manager(store, new FileRuntime(paths, driver), new Exports(paths), new Backups(paths), clock);
        fresh.Recover();
        fresh.Recover();
        Assert.False(runtime.Pending);
        Assert.Equal(2, driver.Restarts);
        Assert.Equal(1, driver.WebRestarts);
        var folder = Path.Join(paths.Exports, "late");
        Assert.Single(Directory.GetFiles(folder));
        Assert.Contains(committed.Uuid.ToString(), File.ReadAllText(Path.Join(folder, "sing-box.json")));
    }

    [Fact]
    public void RecoveryRemovesStaleExportsForRevokedUser()
    {
        var dir = manager.Export("nima");
        Assert.Throws<SbmException>(() => WithFailedExports().Edit("disable", "nima"));
        Assert.False(manager.State.Find("nima").Enabled);
        manager.Recover();
        Assert.False(Directory.Exists(dir));
        Assert.Throws<SbmException>(() => manager.Export("nima"));
        Assert.Equal(2, driver.Restarts);
    }

    [Fact]
    public void ExpiryWhileExportsArePendingAlsoRepairsCore()
    {
        Assert.Throws<SbmException>(() => WithFailedExports().Add(["late"], 1));
        var id = manager.State.Find("late").Uuid.ToString();
        Assert.Contains(id, File.ReadAllText(paths.Core));
        clock.Now = clock.Now.AddDays(1);
        manager.Recover();
        Assert.DoesNotContain(id, File.ReadAllText(paths.Core));
        Assert.False(Directory.Exists(Path.Join(paths.Exports, "late")));
        Assert.False(runtime.Pending);
        manager.Doctor();
    }

    [Fact]
    public void OrphanedRuntimeBlocksReinitializationAndReleasesLock()
    {
        var other = Layout.Local(Path.Join(root, "orphan"));
        using (other.Acquire()) SafeFiles.Write(other.Core, "existing");
        Assert.Throws<SbmException>(() => other.Acquire());
        Assert.Equal("existing", File.ReadAllText(other.Core));
        Assert.False(File.Exists(other.Database));
        File.Delete(other.Core);
        using var held = other.Acquire();
    }

    [Fact]
    public void MissingDomainCannotBeTreatedAsFreshInstall()
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = paths.Database, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM settings";
        cmd.ExecuteNonQuery();
        Assert.Throws<SbmException>(() => manager.Install(Host, "other"));
        Assert.Equal(1, driver.Restarts);
    }

    [Fact]
    public void ForeignComposeIsPreservedDuringFirstInstallRecovery()
    {
        var other = Layout.Local(Path.Join(root, "foreign"));
        using var held = other.Acquire();
        SafeFiles.Write(other.Compose, "foreign");
        var fresh = new FileRuntime(other, new SandboxDriver());
        Assert.Throws<SbmException>(() => fresh.Restore(null));
        Assert.Equal("foreign", File.ReadAllText(other.Compose));
    }

    [Theory]
    [InlineData(48)]
    [InlineData(33554433)]
    public void InvalidBackupLengthCannotMutateLiveState(int size)
    {
        var file = Path.Join(paths.Backups, "invalid");
        using (var stream = File.Create(file)) stream.SetLength(size);
        var account = manager.State.Find("nima");
        Assert.Throws<SbmException>(() => manager.Restore(file, pass));
        Assert.Equal(account, manager.State.Find("nima"));
        Assert.False(runtime.Pending);
        Assert.Equal(1, driver.Restarts);
    }

    [Fact]
    public void ExcessivePassphraseLeavesNoBackup()
    {
        Assert.Throws<SbmException>(() => manager.Backup(new string('x', 1025)));
        Assert.Empty(Directory.GetFiles(paths.Backups));
    }

    [Fact]
    public void DomainValidationPrecedesRestore()
    {
        var backup = manager.Backup(pass);
        manager.SetDomain("new.example.org");
        var previous = File.ReadAllText(paths.Caddy);
        var restarts = driver.Restarts;
        Assert.Throws<SbmException>(() => manager.Restore(backup, pass, domain =>
        {
            Assert.Equal(Host, domain);
            throw new SbmException("Domain rejected");
        }));
        Assert.Equal("new.example.org", manager.State.Domain);
        Assert.Equal(previous, File.ReadAllText(paths.Caddy));
        Assert.Equal(restarts, driver.Restarts);
        Assert.False(runtime.Pending);
    }

    [Fact]
    public void UnmanagedDirectoryIsPreservedDuringSync()
    {
        var file = Path.Join(paths.Exports, ".notes", "v2rayn.txt");
        SafeFiles.Write(file, "unmanaged");
        manager.Reconcile();
        Assert.Equal("unmanaged", File.ReadAllText(file));
    }

    [LinuxFact]
    public void LinuxRejectsRedirectedStorageAndDanglingKey()
    {
        if (!OperatingSystem.IsLinux()) return;
        var link = Path.Join(root, "redirect");
        Directory.CreateSymbolicLink(link, paths.Config);
        Assert.Throws<SbmException>(() => Layout.Local(link).Acquire());
        Assert.False(Directory.Exists(Path.Join(paths.Config, "run")));
        var other = Layout.Local(Path.Join(root, "dangling"));
        using (other.Acquire()) File.CreateSymbolicLink(other.Key, Path.Join(root, "missing"));
        Assert.Throws<SbmException>(() => other.Acquire());
        Assert.False(File.Exists(Path.Join(root, "missing")));
    }

    [LinuxFact]
    public void LinuxRefusesLinkedBackupAndProtectsExportTarget()
    {
        if (!OperatingSystem.IsLinux()) return;
        var target = Path.Join(root, "target");
        SafeFiles.Write(target, "original");
        var alias = Path.Join(paths.Backups, "alias");
        File.CreateSymbolicLink(alias, target);
        Assert.Throws<SbmException>(() => manager.Restore(alias, pass));
        var export = Path.Join(manager.Export("nima"), "sing-box.json");
        File.Delete(export);
        File.CreateSymbolicLink(export, target);
        Assert.Throws<SbmException>(() => manager.Export("nima"));
        Assert.Equal("original", File.ReadAllText(target));
    }

    [LinuxFact]
    public void LinuxReconcileRepairsModesWithoutRestart()
    {
        if (!OperatingSystem.IsLinux()) return;
        var export = Path.Join(manager.Export("nima"), "sing-box.json");
        File.SetUnixFileMode(export, SafeFiles.Private | UnixFileMode.OtherRead);
        File.SetUnixFileMode(paths.Core, SafeFiles.Private | UnixFileMode.GroupRead);
        manager.Reconcile();
        Assert.Equal(SafeFiles.Private, File.GetUnixFileMode(export));
        Assert.Equal(SafeFiles.Private, File.GetUnixFileMode(paths.Core));
        Assert.Equal(1, driver.Restarts);
    }
}
