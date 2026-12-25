using System.Reflection;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace SingBoxManager.Infrastructure;

public sealed class Installer(ICommandRunner runner, DockerDriver driver)
{
    public static void RequireHost()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            !File.ReadLines("/proc/self/status").Any(line => line.StartsWith("Uid:\t0\t0\t")))
            throw new SbmException("Production mode requires Linux x64 and root. Use --sandbox locally.");
    }

    public void Prepare(string host, bool initialized)
    {
        RequireHost();
        var os = File.ReadAllLines("/etc/os-release");
        if (!os.Contains("ID=ubuntu") || !Directory.Exists("/run/systemd/system"))
            throw new SbmException("Ubuntu Server 22.04 or 24.04 with systemd is required.");
        var release = os.Contains("VERSION_CODENAME=noble") ? "noble" :
            os.Contains("VERSION_CODENAME=jammy") ? "jammy" : throw new SbmException("Unsupported Ubuntu version.");
        var exe = Environment.ProcessPath;
        var bundled = Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(a => a.Key == "SbmSingleFile" && a.Value == "true");
        if (exe == null || Path.GetFileName(exe) != "sbm" || bundled != true)
            throw new SbmException("Server installation requires the single-file sbm build.");
        CheckTargets();
        CheckDns(host);
        if (!initialized && IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Any(p => p.Port is 443 or 80)) throw new SbmException("Port 80 or 443 is already in use.");
        if (!File.Exists(DockerDriver.Docker)) InstallDocker(release);
        runner.Run("/usr/bin/systemctl", 90, "enable", "--now", "docker");
        runner.Run(DockerDriver.Docker, 30, "info");
        runner.Run(DockerDriver.Docker, 30, "compose", "version");
        driver.Pull();
    }

    public static void CheckDns(string host)
    {
        var addresses = Dns.GetHostAddressesAsync(Rules.Domain(host)).WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        if (addresses.Length == 0)
            throw new SbmException("The hostname must have a public DNS record. CDN addresses are accepted.");

    }

    private void InstallDocker(string release)
    {
        const string apt = "/usr/bin/apt-get";
        runner.Run(apt, 300, "update");
        runner.Run(apt, 300, "install", "-y", "ca-certificates");
        const string key = "/etc/apt/keyrings/sbm-docker.asc";
        const string source = "/etc/apt/sources.list.d/sbm-docker.list";
        Directory.CreateDirectory("/etc/apt/keyrings");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var data = http.GetByteArrayAsync("https://download.docker.com/linux/ubuntu/gpg").GetAwaiter().GetResult();
        if (Convert.ToHexStringLower(SHA256.HashData(data)) != "1500c1f56fa9e26b9b8f42452a553675796ade0807cdce11975eb98170b3a570")
            throw new SbmException("Unexpected Docker repository signing key.");
        SafeFiles.Write(key, data);
        SafeFiles.Write(source, $"deb [arch=amd64 signed-by={key}] https://download.docker.com/linux/ubuntu {release} stable\n");
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(key, SafeFiles.Private | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        runner.Run(apt, 300, "update");
        runner.Run(apt, 600, "install", "-y", "--no-remove", "docker-ce", "docker-ce-cli",
            "containerd.io", "docker-buildx-plugin", "docker-compose-plugin");
    }

    private const string Target = "/usr/local/bin/sbm";
    private const string UnitRoot = "/etc/systemd/system/";
    private static readonly string[] Units = ["sbm-reconcile.service", "sbm-reconcile.timer"];

    private static void CheckTargets()
    {
        foreach (var unit in Units)
        {
            var path = UnitRoot + unit;
            LocalFiles.CheckParents(path);
            LocalFiles.Check(path, directory: false);
            if (File.Exists(path) && !SafeFiles.Same(path, Assets.Read(unit)))
                throw new SbmException("Unexpected systemd unit. Check the existing SBM installation.");
        }
        LocalFiles.CheckParents(Target);
        LocalFiles.Check(Target, directory: false);
        if (Environment.ProcessPath != Target && File.Exists(Target) && !Units.All(unit => File.Exists(UnitRoot + unit)))
        {
            using var target = File.OpenRead(Target);
            using var source = File.OpenRead(Environment.ProcessPath!);
            if (target.Length != source.Length || !SHA256.HashData(target).SequenceEqual(SHA256.HashData(source)))
                throw new SbmException("An unmanaged sbm executable already exists.");
        }
    }

    // Used only by the guarded upgrade child; the parent owns timer stop/start.
    public void ApplyUpgradeUnits()
    {
        if (Environment.GetEnvironmentVariable("SBM_UPGRADE_CHILD") != "1")
            throw new SbmException("Upgrade command is internal.");
        foreach (var unit in Units)
        {
            var path = UnitRoot + unit;
            LocalFiles.CheckParents(path);
            LocalFiles.Check(path, directory: false);
            SafeFiles.Write(path, Encoding.UTF8.GetBytes(Assets.Read(unit)),
                SafeFiles.Private | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        runner.Run("/usr/bin/systemctl", 30, "daemon-reload");
    }

    public void Schedule()
    {
        CheckTargets();
        if (Environment.ProcessPath != Target)
            SafeFiles.Write(Target, File.ReadAllBytes(Environment.ProcessPath!), SafeFiles.Private | UnixFileMode.UserExecute);
        foreach (var unit in Units)
            SafeFiles.Write(UnitRoot + unit, Encoding.UTF8.GetBytes(Assets.Read(unit)),
                SafeFiles.Private | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        runner.Run("/usr/bin/systemctl", 30, "daemon-reload");
        runner.Run("/usr/bin/systemctl", 30, "enable", "--now", "sbm-reconcile.timer");
    }
}
