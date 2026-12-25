namespace SingBoxManager.Infrastructure;

public static class Profiles
{
    public const int VlessPort = 10001;
    public const int TrojanPort = 10002;
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };
    private static object Ws(string protocol) => new { type = "ws", path = "/" + protocol };
    private static object Dns => new { servers = new[] { new { type = "local", tag = "local" } } };

    public static string Server(Snapshot live) => JsonSerializer.Serialize(new
    {
        log = new { disabled = true },
        dns = Dns,
        inbounds = new object[]
        {
            new
            {
                type = "vless", tag = "vless-in", listen = "0.0.0.0", listen_port = VlessPort,
                users = live.Users.Select(u => new { name = u.Name, uuid = u.Uuid }),
                transport = Ws("vless")
            },
            new
            {
                type = "trojan", tag = "trojan-in", listen = "0.0.0.0", listen_port = TrojanPort,
                users = live.Users.Select(u => new { name = u.Name, password = u.Password }),
                transport = Ws("trojan")
            }
        },
        outbounds = new[] { new { type = "direct", tag = "direct" } },
        route = new
        {
            default_domain_resolver = "local",
            rules = new object[]
            {
                new { action = "resolve" },
                new { ip_is_private = true, action = "reject" },
                new
                {
                    ip_cidr = new[] { "0.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
                        "198.18.0.0/15", "224.0.0.0/3", "::/128", "::1/128", "fe80::/10", "ff00::/8", "fc00::/7" },
                    action = "reject"
                }
            },
            final = "direct"
        }
    }, Pretty);

    public static string Client(string host, User user)
    {
        host = Rules.Domain(host);
        var tls = new { enabled = true, server_name = host, insecure = false };
        object ClientWs(string protocol) => new
        {
            type = "ws", path = "/" + protocol,
            headers = new Dictionary<string, string> { ["Host"] = host }
        };
        return JsonSerializer.Serialize(new
        {
            log = new { level = "info", timestamp = true },
            dns = new
            {
                servers = new object[]
                {
                    new { type = "local", tag = "local" },
                    new
                    {
                        type = "https", tag = "remote", server = "1.1.1.1", server_port = 443,
                        path = "/dns-query", tls = new { enabled = true, server_name = "cloudflare-dns.com" },
                        detour = "proxy"
                    }
                },
                final = "remote"
            },
            inbounds = new object[]
            {
                new
                {
                    type = "tun", tag = "tun-in", address = new[] { "172.19.0.1/30", "fdfe:dcba:9876::1/126" },
                    mtu = 1400, auto_route = true, strict_route = true
                },
                new { type = "mixed", tag = "local-in", listen = "127.0.0.1", listen_port = 2080 }
            },
            outbounds = new object[]
            {
                new { type = "selector", tag = "proxy", outbounds = new[] { "vless", "trojan" }, @default = "vless" },
                new { type = "vless", tag = "vless", server = host, server_port = 443, uuid = user.Uuid, tls, transport = ClientWs("vless") },
                new { type = "trojan", tag = "trojan", server = host, server_port = 443, password = user.Password, tls, transport = ClientWs("trojan") }
            },
            route = new
            {
                auto_detect_interface = true,
                default_domain_resolver = "local",
                rules = new object[]
                {
                    new { port = 53, action = "hijack-dns" },
                    new { action = "sniff" },
                    new { protocol = "dns", action = "hijack-dns" }
                },
                final = "proxy"
            }
        }, Pretty);
    }

    public static string[] Links(string host, User user)
    {
        host = Rules.Domain(host);
        string Link(string protocol, string secret) =>
            $"{protocol}://{Uri.EscapeDataString(secret)}@{host}:443?" +
            (protocol == "vless" ? "encryption=none&" : "") +
            $"security=tls&sni={host}&type=ws&host={host}&path=%2F{protocol}#{Uri.EscapeDataString(user.Name)}-{protocol}";
        return [Link("vless", user.Uuid.ToString()), Link("trojan", user.Password)];
    }

    // Retained as a pure helper for compatibility tests; no Base64 file is written.
    public static string V2rayN(string host, User user) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join("\n", Links(host, user))));

}

public sealed class Exports(Layout paths) : IExports
{
    public string Write(string domain, User user)
    {
        var directory = Path.Join(paths.Exports, Rules.Name(user.Name));
        SafeFiles.Folder(directory);
        void Save(string name, string text)
        {
            var file = Path.Join(directory, name);
            if (!SafeFiles.Same(file, text)) SafeFiles.Write(file, text);
            else LocalFiles.PrivateFile(file);
        }
        var legacy = Path.Combine(directory, "v2rayn.txt");
        SafeFiles.NoLinks(legacy);
        File.Delete(legacy);
        Save("sing-box.json", Profiles.Client(domain, user));
        return directory;
    }

    public void Sync(Snapshot live)
    {
        var names = live.Users.Select(u => u.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var folder in Directory.GetDirectories(paths.Exports))
        {
            LocalFiles.Check(folder, directory: true);
            var name = Path.GetFileName(folder);
            if (!Rules.ValidName(name) || names.Contains(name)) continue;
            File.Delete(Path.Join(folder, "v2rayn.txt"));
            File.Delete(Path.Join(folder, "sing-box.json"));
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        foreach (var user in live.Users) Write(live.Domain, user);
    }
}
