using SingBoxManager.Domain;
using SingBoxManager.Infrastructure;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace SingBoxManager.IntegrationTests;

public sealed class ExternalFactAttribute : FactAttribute
{
    public ExternalFactAttribute(bool core = false)
    {
        if (!File.Exists(Environment.GetEnvironmentVariable("SBM_CADDY")) ||
            (core && !File.Exists(Environment.GetEnvironmentVariable("SBM_SINGBOX"))))
            Skip = "Optional local binaries required. See README.md.";
    }
}

public sealed class NetworkTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("sbm-network-").FullName;
    private readonly List<Process> processes = [];
    private readonly HashSet<int> used = [];
    private readonly X509Certificate2 cert;
    private const string Host = "sbm.test";
    private readonly int tlsPort;
    private readonly int origin;
    private readonly int vless;
    private readonly int trojan;

    public NetworkTests()
    {
        tlsPort = Port();
        origin = Port();
        vless = Port();
        trojan = Port();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + Host, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Host);
        request.CertificateExtensions.Add(san.Build());
        cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        Write("server.pem", cert.ExportCertificatePem());
        Write("key.pem", key.ExportPkcs8PrivateKeyPem());
        Write("index.html", Assets.Read("index.html"));
    }

    private int Port()
    {
        while (true)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (used.Add(port)) return port;
        }
    }

    private void Write(string path, string data) => SafeFiles.Write(Path.Join(folder, path), data);

    private Process Start(string variable, params string[] args)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable(variable)!)
        {
            WorkingDirectory = folder, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["XDG_DATA_HOME"] = folder;
        start.Environment["XDG_CONFIG_HOME"] = folder;
        start.Environment["APPDATA"] = folder;
        start.Environment["LOCALAPPDATA"] = folder;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var process = Process.Start(start)!;
        processes.Add(process);
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        return process;
    }

    private static async Task Wait(Process process, int port)
    {
        for (var i = 0; i < 80; i++)
        {
            if (process.HasExited) throw new InvalidOperationException("Local service exited. Check binary version and host networking permissions.");
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch (SocketException) { await Task.Delay(100); }
        }
        throw new TimeoutException();
    }

    private async Task Web()
    {
        var file = Assets.Caddy(Host)
            .Replace("admin 127.0.0.1:2019", "admin off\n auto_https off")
            .Replace(Host + " {", $"https://{Host}:{tlsPort} {{\n bind 127.0.0.1\n tls server.pem key.pem")
            .Replace("/srv/site", ".")
            .Replace("singbox:10001", $"127.0.0.1:{vless}")
            .Replace("singbox:10002", $"127.0.0.1:{trojan}");
        Write("Caddyfile", file + $"\nhttp://127.0.0.1:{origin} {{\n bind 127.0.0.1\n respond \"sbm-local-origin\"\n}}\n");
        var proc = Start("SBM_CADDY", "run", "--config", "Caddyfile", "--adapter", "caddyfile");
        await Wait(proc, tlsPort);
    }

    [ExternalFact]
    [Trait("Category", "External")]
    public async Task CaddyServesStaticSiteOverPinnedLocalTls()
    {
        await Web();
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false,
            ConnectCallback = async (_, token) =>
            {
                var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await tcp.ConnectAsync(IPAddress.Loopback, tlsPort, token);
                return new NetworkStream(tcp, true);
            },
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, remote, _, errors) =>
                    (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
                    remote != null && cert.RawData.SequenceEqual(remote.GetRawCertData())
            }
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        foreach (var path in new[] { "", "vless", "trojan", "not-found" })
        {
            var result = await http.GetStringAsync($"https://{Host}:{tlsPort}/{path}");
            Assert.Equal(Assets.Read("index.html"), result);
        }
    }

    [ExternalFact]
    [Trait("Category", "External")]
    public async Task CaddyRenewsAnIsolatedShortLivedCertificate()
    {
        var config = $$"""
            {
                admin off
                auto_https disable_redirects
                skip_install_trust
                renew_interval 2s
            }
            https://{{Host}}:{{tlsPort}} {
                bind 127.0.0.1
                tls {
                    issuer internal {
                        lifetime 15s
                    }
                }
                respond "ok"
            }
            """;
        Write("renew.Caddyfile", config);
        var server = Start("SBM_CADDY", "run", "--config", "renew.Caddyfile", "--adapter", "caddyfile");
        await Wait(server, tlsPort);
        string? serial = null;
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(1000);
            var path = Directory.EnumerateFiles(folder, "sbm.test.crt", SearchOption.AllDirectories).FirstOrDefault();
            if (path is null) continue;
            using var leaf = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(path));
            serial ??= leaf.SerialNumber;
            if (serial == leaf.SerialNumber) continue;
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, tlsPort);
            await using var tls = new SslStream(tcp.GetStream(), false, (_, remote, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 && remote != null &&
                leaf.RawData.SequenceEqual(remote.GetRawCertData()));
            try
            {
                await tls.AuthenticateAsClientAsync(Host).WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(tls.IsAuthenticated);
                return;
            }
            catch (System.Security.Authentication.AuthenticationException) { }
        }
        Assert.Fail("No renewed certificate served within the test window.");
    }

    [ExternalFact(true)]
    [Trait("Category", "External")]
    public async Task CompleteMobileProfilePassesSingBoxCheck()
    {
        Write("mobile.json", Profiles.Client(Host, User.Create("test", null, DateTimeOffset.UtcNow)));
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("SBM_SINGBOX")!)
        {
            WorkingDirectory = folder, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "check", "-c", "mobile.json" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
        finally
        {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
        }
        await Task.WhenAll(stdout, stderr);
        Assert.True(process.ExitCode == 0, "Full exported profile failed sing-box check: " + await stderr);
    }

    [ExternalFact(true)]
    [Trait("Category", "External")]
    public async Task RealVlessAndTrojanCarryLocalHttpThroughTlsWebSockets()
    {
        await Web();
        var user = User.Create("test", null, DateTimeOffset.UtcNow);
        var config = JsonNode.Parse(Profiles.Server(new Snapshot(Host, [user])))!;
        var listeners = config["inbounds"]!.AsArray();
        listeners[0]!["listen_port"] = vless;
        listeners[1]!["listen_port"] = trojan;
        foreach (var listener in listeners) listener!["listen"] = "127.0.0.1";
        config["route"]!["rules"]!.AsArray().Insert(0, new JsonObject
        {
            ["ip_cidr"] = "127.0.0.1/32", ["port"] = origin, ["action"] = "route", ["outbound"] = "direct"
        });
        Write("server.json", config.ToJsonString());
        var core = Start("SBM_SINGBOX", "run", "-c", "server.json");
        await Wait(core, vless);
        await Wait(core, trojan);

        foreach (var protocol in new[] { "vless", "trojan" })
        {
            var localPort = Port();
            var client = JsonNode.Parse(Profiles.Client(Host, user))!;
            // Loopback transport test must not create a real system TUN or change routes.
            var clientInbounds = client["inbounds"]!.AsArray();
            clientInbounds.RemoveAt(0);
            clientInbounds[0]!["listen_port"] = localPort;
            client["route"]!["auto_detect_interface"] = false;
            var outbounds = client["outbounds"]!.AsArray();
            outbounds[0]!["default"] = protocol;
            foreach (var outbound in outbounds.Skip(1))
            {
                outbound!["server"] = "127.0.0.1";
                outbound["server_port"] = tlsPort;
                outbound["tls"]!["certificate_path"] = "server.pem";
            }
            Write(protocol + ".json", client.ToJsonString());
            var proxy = Start("SBM_SINGBOX", "run", "-c", protocol + ".json");
            await Wait(proxy, localPort);
            using var socket = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await socket.ConnectAsync(IPAddress.Loopback, localPort, timeout.Token);
            await using var stream = socket.GetStream();
            var message = $"GET http://127.0.0.1:{origin}/ HTTP/1.1\r\nHost: 127.0.0.1:{origin}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(message), timeout.Token);
            using var reader = new StreamReader(stream);
            var result = await reader.ReadToEndAsync(timeout.Token);
            Assert.Contains("sbm-local-origin", result);
        }
    }

    public void Dispose()
    {
        foreach (var process in processes.AsEnumerable().Reverse())
        {
            if (!process.HasExited) process.Kill(true);
            process.WaitForExit(3000);
            process.Dispose();
        }
        cert.Dispose();
        Directory.Delete(folder, true);
    }
}
