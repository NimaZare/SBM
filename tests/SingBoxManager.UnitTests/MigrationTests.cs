using System.Text;
using SingBoxManager.Domain;
using SingBoxManager.Infrastructure;

namespace SingBoxManager.UnitTests;

public sealed class MigrationTests
{
    private sealed class Timer(bool failStart) : ICommandRunner
    {
        public bool Active { get; private set; } = true;
        public void Run(string executable, int seconds, params string[] args)
        {
            if (args[0] == "stop") Active = false;
            if (args[0] == "start")
            {
                if (failStart) { failStart = false; throw new SbmException("Timer startup failed."); }
                Active = true;
            }
            if (args[0] == "is-active" && !Active) throw new SbmException("Inactive timer.");
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("upgrade-apply")]
    [InlineData("status")]
    [InlineData("timer")]
    public void UpgradeKeepsAccountsAndRestoresSnapshotOnFailure(string scenario)
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("sbm-migrate-").FullName;
        try
        {
            var paths = Layout.Local(dir);
            var user = User.Create("alpha", null, DateTimeOffset.UtcNow);
            using (paths.Acquire())
            using (var vault = new Vault(paths))
            using (var db = new SqliteStore(paths, vault))
                db.Save(new Snapshot("vpn.example.org", [user]), "install");
            var key = File.ReadAllBytes(paths.Key);
            var dbBytes = File.ReadAllBytes(paths.Database);
            var old = "#!/bin/sh\nset -e\ncase $1 in doctor|reconcile) echo $1 >> '" + dir + "/events';; *) exit 5;; esac\n";
            var target = Path.Join(dir, "sbm");
            SafeFiles.Write(target, Encoding.UTF8.GetBytes(old), SafeFiles.Private | UnixFileMode.UserExecute);
            foreach (var unit in new[] {"sbm-reconcile.timer", "sbm-reconcile.service"})
                SafeFiles.Write(Path.Join(dir, unit), "old");
            var script = $"""
                #!/bin/sh
                set -e
                if [ "$1" = --version ]; then echo 0.3.0; exit 0; fi
                if [ "$1" = upgrade-apply ]; then
                    echo changed > '{dir}/sbm-reconcile.timer'
                    if [ '{scenario}' != success ]; then
                        echo broken > '{paths.Key}'
                        echo broken > '{paths.Database}'
                    fi
                fi
                if [ "$1" = '{scenario}' ]; then exit 7; fi
                exit 0
                """;
            var timer = new Timer(scenario == "timer");
            void Apply() => Upgrader.Apply(paths, target, dir, dir,
                (new Version(0, 3, 0), Encoding.UTF8.GetBytes(script)), timer);
            if (scenario == "success")
            {
                Apply();
                Assert.Equal(script, File.ReadAllText(target));
            }
            else
            {
                Assert.Throws<SbmException>(Apply);
                Assert.Equal(old, File.ReadAllText(target));
                Assert.Equal("old", File.ReadAllText(Path.Join(dir, "sbm-reconcile.timer")));
                Assert.Equal("doctor\nreconcile\ndoctor\n", File.ReadAllText(Path.Join(dir, "events")));
                Assert.Equal(dbBytes, File.ReadAllBytes(paths.Database));
            }
            Assert.True(timer.Active);
            Assert.Equal(key, File.ReadAllBytes(paths.Key));
            using var restored = new Vault(paths);
            using var store = new SqliteStore(paths, restored);
            Assert.Equal(user, store.Load()!.Find("alpha"));
        }
        finally { Directory.Delete(dir, true); }
    }
}
