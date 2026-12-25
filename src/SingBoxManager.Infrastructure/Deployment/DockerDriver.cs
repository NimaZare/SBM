using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace SingBoxManager.Infrastructure;

public sealed class DockerDriver(Layout paths, ICommandRunner process, Action<string, int>? probe = null) : IServiceDriver
{
    public const string Docker = "/usr/bin/docker";
    private static string Image(string name) => Assets.Read("compose.yaml").Split('\n')
        .Select(x => x.Trim()).Where(x => x.StartsWith("image: " + name + ":", StringComparison.Ordinal)).Distinct().Single()[7..];

    private void Compose(params string[] args) => process.Run(Docker, args.Contains("sbm-probe") ? 10 : 150,
        ["compose", "--project-name", "sbm", "--file", paths.Compose, .. args]);

    public void Pull()
    {
        foreach (var image in new[] { Image("ghcr.io/sagernet/sing-box"), Image("caddy") })
            process.Run(Docker, 300, "pull", image);
    }

    public void Check(string config, string caddy)
    {
        var temp = Path.Join(paths.Run, "check-" + Guid.NewGuid().ToString("N"));
        SafeFiles.Folder(temp);
        try
        {
            var core = Path.Join(temp, "config.json");
            var web = Path.Join(temp, "Caddyfile");
            SafeFiles.Write(core, config);
            SafeFiles.Write(web, caddy);
            void CheckImage(string source, string target, string executable, string image, params string[] args)
            {
                string[] capabilities = executable == "caddy" ? ["--cap-add", "NET_BIND_SERVICE"] : [];
                process.Run(Docker, 60, ["run", "--rm", "--network", "none", "--cap-drop", "ALL", .. capabilities,
                    "--security-opt", "no-new-privileges", "-v", $"{source}:{target}:ro",
                    "--entrypoint", executable, image, .. args]);
            }
            CheckImage(core, "/config.json", "sing-box", Image("ghcr.io/sagernet/sing-box"),
                "check", "-c", "/config.json");
            CheckImage(web, "/etc/caddy/Caddyfile", "caddy", Image("caddy"),
                "validate", "--config", "/etc/caddy/Caddyfile", "--adapter", "caddyfile");
        }
        finally { Directory.Delete(temp, true); }
    }

    private const int DrainSeconds = 300;
    private string ActiveFile => Path.Combine(paths.Config, "caddy", "active.Caddyfile");
    private string DrainFile => Path.Combine(paths.Config, "drain-until");
    private string Slot(string color) => "singbox-" + color;
    private string SlotConfig(string color) => Path.Combine(paths.Config, "sing-box-" + color, "config.json");
    private static string Other(string color) => color == "blue" ? "green" : "blue";
    private static string Routed(string caddy, string color) => caddy.Replace("singbox:", "singbox-" + color + ":");
    private string? Active()
    {
        SafeFiles.NoLinks(ActiveFile);
        if (!File.Exists(ActiveFile)) return null;
        var text = File.ReadAllText(ActiveFile);
        var blue = text.Contains("singbox-blue:10001") && text.Contains("singbox-blue:10002");
        var green = text.Contains("singbox-green:10001") && text.Contains("singbox-green:10002");
        if (blue == green) throw new SbmException("Invalid active slot configuration.");
        return blue ? "blue" : "green";
    }

    private DateTimeOffset DrainUntil()
    {
        SafeFiles.NoLinks(DrainFile);
        if (!File.Exists(DrainFile)) return DateTimeOffset.MinValue;
        return long.TryParse(File.ReadAllText(DrainFile), out var value) &&
            value >= 0 && value <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(value) : throw new SbmException("Invalid drain state.");
    }

    private void Drain(bool immediate)
    {
        if (!immediate)
        {
            var delay = DrainUntil() - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                if (delay > TimeSpan.FromSeconds(DrainSeconds + 5)) throw new SbmException("Invalid drain deadline or clock change.");
                Thread.Sleep(delay);
            }
        }
    }

    private static HashSet<string> Credentials(string config)
    {
        using var doc = JsonDocument.Parse(config);
        return doc.RootElement.GetProperty("inbounds").EnumerateArray()
            .SelectMany(i => i.GetProperty("users").EnumerateArray().Select(u =>
                i.GetProperty("type").GetString() + ":" + u.GetRawText())).ToHashSet(StringComparer.Ordinal);
    }

    private bool Revoked(string color, string next)
    {
        SafeFiles.NoLinks(SlotConfig(color));
        return File.Exists(SlotConfig(color)) && !Credentials(File.ReadAllText(SlotConfig(color))).IsSubsetOf(Credentials(next));
    }

    public bool Matches(string config, string caddy)
    {
        var active = Active();
        return active != null && SafeFiles.Same(SlotConfig(active), config) && SafeFiles.Same(ActiveFile, Routed(caddy, active));
    }

    private void CheckCandidate(string color, string host)
    {
        const string request = """
            printf 'GET /%s HTTP/1.1\r\nHost: %s\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n' "$3" "$4" |
              nc -w 2 "$1" "$2" | head -n 1 | grep -q '^HTTP/1.1 101'
            """;
        foreach (var endpoint in new[] { (Port: "10001", Path: "vless"), (Port: "10002", Path: "trojan") })
        {
            var ready = false;
            for (var attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    Compose("exec", "-T", "caddy", "sh", "-c", request, "sbm-probe", Slot(color), endpoint.Port, endpoint.Path, host);
                    ready = true;
                    break;
                }
                catch (SbmException) when (attempt < 7) { Thread.Sleep(500); }
            }
            if (!ready) throw new SbmException("Candidate WebSocket is not ready.");
        }
    }

    private void Reload() => Compose("exec", "-T", "caddy", "caddy", "reload", "--config",
        "/etc/caddy/active.Caddyfile", "--adapter", "caddyfile", "--address", "127.0.0.1:2019");
    private void Health(string host, int seconds)
    {
        if (probe is null) WaitForHealth(host, seconds);
        else probe(host, seconds);
    }

    private void Retire(string color)
    {
        if (!File.Exists(SlotConfig(color))) return;
        Compose("stop", "--timeout", "5", Slot(color));
        Compose("rm", "--force", Slot(color));
        File.Delete(SlotConfig(color));
    }

    public void Apply(string host, bool core, bool web, bool recreate)
    {
        Compose("config", "--quiet");
        var config = File.ReadAllText(paths.Core);
        var caddy = File.ReadAllText(paths.Caddy);
        var active = Active();
        if (recreate || active == null)
        {
            SafeFiles.Write(SlotConfig("blue"), config);
            SafeFiles.Write(ActiveFile, Routed(caddy, "blue"));
            Compose("up", "-d", "--force-recreate", "--remove-orphans", "--no-deps", Slot("blue"), "caddy");
            Health(host, 150);
            Retire("green");
            File.Delete(DrainFile);
            return;
        }
        if ((!core && !web) || Matches(config, caddy)) { Health(host, 25); return; }
        var previous = File.ReadAllText(ActiveFile);
        if (!core)
        {
            try
            {
                SafeFiles.Write(ActiveFile, Routed(caddy, active));
                Reload();
                Health(host, 150);
            }
            catch
            {
                SafeFiles.Write(ActiveFile, previous);
                Reload();
                throw;
            }
            return;
        }

        // Two bounded slots: rapid additions wait for the previous five-minute drain.
        // On revocation, retire any generation with revoked credentials immediately.
        var candidate = Other(active);
        var revoke = Revoked(active, config) || Revoked(candidate, config);
        Drain(revoke);
        Retire(candidate);
        SafeFiles.Write(SlotConfig(candidate), config);
        var switching = false;
        try
        {
            Compose("up", "-d", "--force-recreate", "--no-deps", Slot(candidate));
            CheckCandidate(candidate, host);
            SafeFiles.Write(DrainFile, (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + DrainSeconds + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            switching = true;
            SafeFiles.Write(ActiveFile, Routed(caddy, candidate));
            Reload();
            Health(host, 25);
            if (revoke)
            {
                Retire(active);
                File.Delete(DrainFile);
            }
            else
            {
                SafeFiles.Write(DrainFile, (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + DrainSeconds + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        catch
        {
            // Keep the previous slot serving. If restoring routing fails, leave both slots
            // and let the existing durable manager journal drive recovery.
            if (switching)
            {
                SafeFiles.Write(ActiveFile, previous);
                Reload();
            }
            Retire(candidate);
            File.Delete(DrainFile);
            throw;
        }
    }

    public void Maintain()
    {
        var active = Active();
        if (active != null && DrainUntil() <= DateTimeOffset.UtcNow)
        {
            Retire(Other(active));
            File.Delete(DrainFile);
        }
    }

    public void EnsureRunning()
    {
        var active = Active() ?? throw new SbmException("No active slot; run reconcile.");
        Compose("up", "-d", "--no-deps", Slot(active), "caddy");
    }
    public void Stop() => Compose("down", "--timeout", "5");
    public void Probe(string host) => Health(host, 8);
    public void ProbePublic(string host)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try { CheckEndpoints(host, timeout.Token, true).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or SocketException or WebSocketException or OperationCanceledException)
        { throw new SbmException("Public HTTPS or WebSocket check failed. Verify CDN origin TLS, WebSocket and cache rules."); }
    }

    private static void WaitForHealth(string host, int seconds)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!timeout.IsCancellationRequested)
        {
            try
            {
                CheckEndpoints(host, timeout.Token).GetAwaiter().GetResult();
                return;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or SocketException or WebSocketException)
            {
                if (!timeout.IsCancellationRequested) Thread.Sleep(750);
            }
        }
        throw new SbmException("HTTPS or WebSocket health check failed.");
    }

    private static async Task CheckEndpoints(string host, CancellationToken token, bool publicDns = false)
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectCallback = publicDns ? null : async (_, cancellation) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, 443, cancellation);
                    return new NetworkStream(socket, true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 1024 * 1024 };
        var home = await client.GetStringAsync($"https://{host}/", token);
        if (home != Assets.Read("index.html")) throw new HttpRequestException();
        foreach (var path in new[] { "vless", "trojan" })
        {
            using var ws = new ClientWebSocket();
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
            handshake.CancelAfter(TimeSpan.FromSeconds(5));
            await ws.ConnectAsync(new Uri($"wss://{host}/{path}"), client, handshake.Token);
            if (ws.State != WebSocketState.Open) throw new HttpRequestException();
        }
    }
}
