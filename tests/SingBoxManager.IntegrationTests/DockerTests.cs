using SingBoxManager.Domain;
using SingBoxManager.Infrastructure;

namespace SingBoxManager.IntegrationTests;

public sealed class DockerTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("sbm-docker-").FullName;
    private readonly Layout paths;
    private readonly DockerDriver driver;
    private readonly RecordingRunner runner = new();
    private readonly FileStream operation;

    private sealed class RecordingRunner : ICommandRunner
    {
        public List<string[]> Calls { get; } = [];
        public int FailAt { get; set; }
        public void Run(string executable, int seconds, params string[] args)
        {
            Assert.Equal("/usr/bin/docker", executable);
            Assert.True(seconds > 0);
            Calls.Add(args);
            if (Calls.Count == FailAt) throw new SbmException("Injected Docker failure.");
        }
    }

    public DockerTests()
    {
        paths = Layout.Local(root);
        operation = paths.Acquire();
        driver = new DockerDriver(paths, runner, (_, _) => { });
    }

    [Fact]
    public void BothImagesAreDigestPinned()
    {
        driver.Pull();
        Assert.Equal(2, runner.Calls.Count);
        Assert.All(runner.Calls, args =>
        {
            Assert.Equal("pull", args[0]);
            Assert.Matches("@sha256:[a-f0-9]{64}$", args[1]);
        });
    }

    [Fact]
    public void ValidationIsOfflineAndDoesNotPutCredentialsIntoArguments()
    {
        var user = User.Create("guest", 3, DateTimeOffset.UtcNow);
        driver.Check(Profiles.Server(new Snapshot("demo.example.org", [user])), Assets.Caddy("demo.example.org"));
        Assert.Equal(2, runner.Calls.Count);
        Assert.All(runner.Calls, args =>
        {
            var argLine = string.Join(" ", args);
            Assert.Contains("--network none", argLine);
            Assert.Contains("--cap-drop ALL", argLine);
            Assert.Contains(":ro", argLine);
            Assert.DoesNotContain(user.Password, argLine);
            Assert.DoesNotContain(user.Uuid.ToString(), argLine);
        });
        Assert.Empty(Directory.GetDirectories(paths.Run, "check-*"));
    }

    [Fact]
    public void InvalidImageNeverLeavesStagedSecrets()
    {
        runner.FailAt = 1;
        Assert.Throws<SbmException>(() => driver.Check("{}", ""));
        Assert.Empty(Directory.GetDirectories(paths.Run, "check-*"));
    }

    [Fact]
    public void AddingUserStartsInactiveSlotBeforeReloadWithoutRestartingActiveSlot()
    {
        var first = User.Create("alpha", null, DateTimeOffset.UtcNow);
        var second = User.Create("beta", null, DateTimeOffset.UtcNow);
        SafeFiles.Write(paths.Core, Profiles.Server(new Snapshot("demo.example.org", [first])));
        SafeFiles.Write(paths.Caddy, Assets.Caddy("demo.example.org"));
        driver.Apply("demo.example.org", true, true, true);
        runner.Calls.Clear();
        SafeFiles.Write(paths.Core, Profiles.Server(new Snapshot("demo.example.org", [first, second])));
        driver.Apply("demo.example.org", true, false, false);
        var up = runner.Calls.FindIndex(c => c.Contains("up") && c.Contains("singbox-green"));
        var reload = runner.Calls.FindIndex(c => c.Contains("reload"));
        Assert.True(up >= 0 && reload > up);
        Assert.DoesNotContain(runner.Calls, c => c.Contains("restart") || (c.Contains("stop") && c.Contains("singbox-blue")));
        Assert.Contains("singbox-green:10001", File.ReadAllText(Path.Combine(paths.Config, "caddy", "active.Caddyfile")));
        var deadlineFile = Path.Combine(paths.Config, "drain-until");
        var deadline = DateTimeOffset.FromUnixTimeSeconds(long.Parse(File.ReadAllText(deadlineFile), System.Globalization.CultureInfo.InvariantCulture));
        Assert.InRange((deadline - DateTimeOffset.UtcNow).TotalSeconds, 295, 301);
        runner.Calls.Clear();
        driver.Maintain();
        Assert.Empty(runner.Calls);
        Assert.True(File.Exists(Path.Combine(paths.Config, "sing-box-blue", "config.json")));
        // Fast-forward the persisted deadline in this isolated test only.
        SafeFiles.Write(deadlineFile, DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        driver.Maintain();
        Assert.Contains(runner.Calls, c => c.Contains("stop") && c.Contains("singbox-blue"));
        Assert.Contains(runner.Calls, c => c.Contains("rm") && c.Contains("singbox-blue"));
        Assert.DoesNotContain(runner.Calls, c => c.Contains("singbox-green"));
        Assert.False(File.Exists(Path.Combine(paths.Config, "sing-box-blue", "config.json")));
        Assert.False(File.Exists(deadlineFile));
    }

    public void Dispose()
    {
        operation.Dispose();
        Directory.Delete(root, true);
    }
}
