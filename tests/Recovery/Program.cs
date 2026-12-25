using System.Diagnostics;
using SingBoxManager.Application;
using SingBoxManager.Domain;
using SingBoxManager.Infrastructure;

internal static class Program
{
    public static void Require(bool condition, string message)
    {
        if (!condition) throw new SbmException(message);
    }

    public static int Main(string[] args)
    {
        try
        {
            Require(args.Length == 3, "Run the supplied WSL script.");
            var root = Path.GetFullPath(args[0]);
            var project = args[1];
            Require(root.StartsWith("/tmp/sbm-recovery-", StringComparison.Ordinal) &&
                project.StartsWith("sbmtest", StringComparison.Ordinal) && project.Length == 23 &&
                project[7..].All(char.IsAsciiHexDigit), "Invalid test workspace.");
            Require(int.TryParse(args[2], out var port) && port is > 1024 and < 65536, "Invalid TLS port.");
            var paths = Layout.Local(root);
            Require(!Directory.Exists(paths.Data) && !File.Exists(paths.Compose) && Directory.Exists(Path.Join(paths.Config, "tls")), "Expected an empty workspace.");
            using var operation = paths.Acquire();
            using var vault = new Vault(paths);
            using var store = new SqliteStore(paths, vault);
            var owner = Environment.GetEnvironmentVariable("SBM_RECOVERY_USER") ?? "";
            var ids = owner.Split(':');
            Require(ids.Length == 2 && ids.All(id => id.Length > 0 && id.All(char.IsAsciiDigit)),
                "Run test-recovery.sh to set the test UID and GID.");
            var runner = new TestDocker(paths, project, owner);
            var driver = new DockerDriver(paths, runner);
            var runtime = new FileRuntime(paths, driver);
            var manager = new Manager(store, runtime, new Exports(paths), new Backups(paths), TimeProvider.System);
            var compose = Assets.Read("compose.yaml");
            Require(compose.Contains($"127.0.0.1:{port}:443/tcp") && !compose.Contains("80:80/tcp") &&
                !compose.Contains("public.ecr.aws") && compose.Contains("image: caddy:") &&
                compose.Contains("image: ghcr.io/sagernet/sing-box:"), "Unsafe Compose configuration.");

            foreach (var service in new[] { "singbox-blue", "singbox-green", "caddy" })
                Require(compose.Contains($"  {service}:\n    user: \"{owner}\"\n", StringComparison.Ordinal),
                    "Test service is missing its bind-mount owner: " + service);
            manager.Install("sbm.test", "owner");
            var initial = manager.State.Find("owner");
            var blue = runner.Identity("singbox-blue");
            var caddy = runner.Identity("caddy");
            var exports = SnapshotExports(paths);
            Require(exports.Count == 1, "Expected JSON only.");
            if (OperatingSystem.IsLinux())
            {
                foreach (var file in new[] { paths.Core, paths.Caddy, paths.Site,
                    Path.Combine(paths.Config, "sing-box-blue", "config.json"),
                    Path.Combine(paths.Config, "caddy", "active.Caddyfile"),
                    Path.Combine(paths.Config, "tls", "test.key") })
                    Require(File.GetUnixFileMode(file) == SafeFiles.Private, "Expected 0600 on " + Path.GetFileName(file));
            }
            Console.WriteLine("[1/5] PASS  Fresh blue slot, HTTPS and both routes");

            manager.Add(["alice", "bob"], 7);
            var green = runner.Identity("singbox-green");
            Require(blue == runner.Identity("singbox-blue") && caddy == runner.Identity("caddy"),
                "Active blue or Caddy restarted during addition.");
            Require(manager.State.Users.Length == 3 && manager.State.Find("owner") == initial, "User state changed unexpectedly.");
            var stable = manager.State;
            var profiles = SnapshotExports(paths);
            Require(profiles.Count == 3 && Preserved(exports, profiles), "Previous profiles changed.");
            var config = File.ReadAllBytes(paths.Core);
            Require(runtime.Matches(stable.Live(DateTimeOffset.UtcNow)), "Active config differs from database.");
            // Verify the real five-minute deadline without making every CI run sleep five minutes.
            var drainFile = Path.Combine(paths.Config, "drain-until");
            var until = DateTimeOffset.FromUnixTimeSeconds(long.Parse(File.ReadAllText(drainFile), System.Globalization.CultureInfo.InvariantCulture));
            var remaining = until - DateTimeOffset.UtcNow;
            Require(remaining > TimeSpan.FromMinutes(4) && remaining <= TimeSpan.FromSeconds(301), "Expected a five-minute drain.");
            manager.Reconcile();
            Require(blue == runner.Identity("singbox-blue"), "Old blue removed before drain expiry.");
            // Isolated test state only: simulate an elapsed deadline, then exercise actual Docker cleanup.
            SafeFiles.Write(drainFile, DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            manager.Reconcile();
            Require(!runner.HasContainer("singbox-blue") && green == runner.Identity("singbox-green") &&
                caddy == runner.Identity("caddy"), "Expired blue was not removed or the active slot restarted.");
            Require(!File.Exists(drainFile), "Drain deadline was not cleared.");
            Console.WriteLine("[2/5] PASS  Five-minute drain and expired-container removal; green and Caddy retained");

            runner.ArmFault = true;
            bool failedAsExpected = false;
            try { manager.Add(["rejected"], 7); }
            catch (SbmException) when (runner.FaultObserved) { failedAsExpected = true; }
            Require(failedAsExpected && runner.FaultObserved, "Failure injection did not occur.");
            Require(green == runner.Identity("singbox-green") && caddy == runner.Identity("caddy"), "Serving green or Caddy changed after failed candidate.");
            Console.WriteLine("[3/5] PASS  Failed candidate did not replace healthy green");

            Require(!runtime.Pending && File.ReadAllBytes(paths.Core).SequenceEqual(config), "Rollback did not restore config.");
            Require(manager.State.Domain == stable.Domain && manager.State.Users.SequenceEqual(stable.Users), "Rollback failed.");
            Require(Preserved(profiles, SnapshotExports(paths)) && !Directory.Exists(Path.Combine(paths.Exports, "rejected")), "Unexpected export.");
            manager.Doctor();
            Console.WriteLine("[4/5] PASS  Previous state and routes verified after rollback");

            manager.Edit("disable", "alice");
            Require(!Directory.Exists(Path.Combine(paths.Exports, "alice")) && SnapshotExports(paths).Count == 2 &&
                !File.ReadAllText(paths.Core).Contains(stable.Find("alice").Password, StringComparison.Ordinal), "Disable failed.");
            var last = runner.Identity("singbox-blue");
            manager.Reconcile();
            manager.Doctor();
            Require(runner.Identity("singbox-blue") == last && runner.Identity("caddy") == caddy, "Unnecessary restart after recovery.");
            Console.WriteLine("[5/5] PASS  Revocation and no-op reconcile");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAILED: " + (ex is SbmException ? ex.Message : ex.GetType().Name));
            return 1;
        }
    }

    private static Dictionary<string, byte[]> SnapshotExports(Layout paths) =>
        Directory.GetFiles(paths.Exports, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(paths.Exports, f), File.ReadAllBytes);

    private static bool Preserved(Dictionary<string, byte[]> before, Dictionary<string, byte[]> after) =>
        before.All(e => after.TryGetValue(e.Key, out var bytes) && bytes.SequenceEqual(e.Value));
}

internal sealed class TestDocker(Layout paths, string project, string owner) : ICommandRunner
{
    internal const string ExpectedFailure = "Test candidate failed to start.";
    public bool ArmFault { get; set; }
    public bool FaultObserved { get; private set; }

    private static (int Code, string Text) Exec(string program, int timeout, params string[] args)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new SbmException("Could not launch a test command.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout * 1000))
        {
            process.Kill(true);
            throw new SbmException("Timeout in " + program);
        }
        var output = stdout.GetAwaiter().GetResult();
        var errors = stderr.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
        {
            Console.Error.WriteLine($"Test process {program} exited {process.ExitCode}: {errors}");
        }
        return (process.ExitCode, output);
    }

    private string Query(params string[] args)
    {
        var result = Exec("docker", 20, args);
        Program.Require(result.Code == 0, "Docker inspection failed.");
        return result.Text.Trim();
    }

    private string Container(string name)
    {
        var id = Query("compose", "-p", project, "-f", paths.Compose, "ps", "--all", "--quiet", name);
        Program.Require(id.Length >= 12 && id.All(char.IsAsciiHexDigit), "Missing test container: " + name);
        return id;
    }

    public bool HasContainer(string name) => Query("compose", "-p", project, "-f", paths.Compose, "ps", "--all", "--quiet", name).Length != 0;

    public (string Id, string Start) Identity(string name)
    {
        var id = Container(name);
        var state = Query("inspect", "--format", "{{.State.Running}} {{.State.StartedAt}}", id);
        Program.Require(state.StartsWith("true ", StringComparison.Ordinal), name + " is not running.");
        return (id, state[5..]);
    }

    public void Run(string executable, int seconds, params string[] args)
    {
        Program.Require(executable == DockerDriver.Docker, "Unexpected executable.");
        if (args[0] == "run")
        {
            Program.Require(args.Contains("--rm") && args.Contains("none"), "Unexpected image check.");
            var extra = args.Contains("caddy") ? new[] { "-v", $"{paths.Config}/tls:/test-tls:ro" } : Array.Empty<string>();
            var check = Exec("docker", seconds, ["run", "--pull=never", "--user", owner, .. extra, .. args.Skip(1)]);
            Program.Require(check.Code == 0, "Docker validation failed for " + (args.Contains("caddy") ? "Caddy" : "Sing-box"));
            return;
        }
        Program.Require(args is ["compose", "--project-name", "sbm", "--file", _, _, ..] && args[4] == paths.Compose,
            "Unexpected Compose invocation.");
        args[2] = project;
        var verb = args[5];
        if (verb == "up") args = [.. args.Take(6), "--pull", "never", "--no-build", .. args.Skip(6)];
        if (verb == "up" && args.Contains("singbox-blue") && ArmFault)
        {
            ArmFault = false;
            FaultObserved = true;
            throw new SbmException(ExpectedFailure);
        }
        var result = Exec("docker", seconds, args);
        Program.Require(result.Code == 0, "Docker Compose failed during " + verb);
    }
}
