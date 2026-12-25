using SingBoxManager.Domain;
using SingBoxManager.Infrastructure;
using System.Text;
using System.Text.Json;

namespace SingBoxManager.UnitTests;

public class RulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 10, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("../root")]
    [InlineData("alice/bob")]
    [InlineData("a\\b")]
    [InlineData("con")]
    [InlineData("nul")]
    [InlineData("com1")]
    [InlineData("A")]
    [InlineData("test\n")]
    [InlineData("a;echo")]
    [InlineData("a b")]
    [InlineData("")]
    [InlineData("a12345678901234567890123456789012")]
    public void RejectsUnsafeNames(string name) => Assert.Throws<SbmException>(() => Rules.Name(name));

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("https://a.example")]
    [InlineData("a.example:443")]
    [InlineData("example.org\n{}")]
    [InlineData("x-._net")]
    [InlineData("*.example.org")]
    [InlineData("bad..org")]
    [InlineData("a.com/")]
    public void RejectsHostInjection(string name) => Assert.Throws<SbmException>(() => Rules.Domain(name));

    [Fact]
    public void NormalizesFqdn() => Assert.Equal("a-1.example.org", Rules.Domain("A-1.Example.ORG"));

    [Fact]
    public void ExpiryBoundaryAndRenewalAreUtc()
    {
        var user = User.Create("nima", 1, Now);
        Assert.True(user.Active(Now.AddDays(1).AddTicks(-1)));
        Assert.False(user.Active(Now.AddDays(1)));
        Assert.Equal(Now.AddDays(3), user.Renew(2, Now).Expires);
        Assert.Equal(Now.AddDays(5), user.Renew(2, Now.AddDays(3)).Expires);
        Assert.False((user with { Enabled = false }).Renew(30, Now).Active(Now));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(3651)]
    public void InvalidDurationsFail(int days) => Assert.Throws<SbmException>(() => User.Create("nima", days, Now));

    [Fact]
    public void CredentialUniquenessAndRedaction()
    {
        var users = Enumerable.Range(1, 100).Select(i => User.Create("u" + i, null, Now)).ToArray();
        Assert.Equal(100, users.DistinctBy(u => u.Password).Count());
        Assert.Equal(100, users.DistinctBy(u => u.Uuid).Count());
        Assert.All(users, u => Assert.Equal(u.Name, u.ToString()));
        var dupe = users[0] with { Name = "duplicate" };
        Assert.Throws<SbmException>(() => new Snapshot("demo.test", [.. users, dupe]).Checked());
    }

    [Fact]
    public void Base64ContainsTwoImportableLinksWithCorrectParameters()
    {
        var user = User.Create("nima", null, Now);
        var data = Profiles.V2rayN("sbm.example.org", user);
        var links = Encoding.UTF8.GetString(Convert.FromBase64String(data)).Split('\n');
        Assert.Equal(2, links.Length);
        Assert.StartsWith($"vless://{user.Uuid}@", links[0]);
        Assert.StartsWith($"trojan://{user.Password}@", links[1]);
        foreach (var text in links)
        {
            var uri = new Uri(text);
            Assert.Equal("sbm.example.org", uri.Host);
            Assert.Equal(443, uri.Port);
            Assert.Contains("type=ws", uri.Query);
            Assert.Contains("security=tls", uri.Query);
            Assert.Contains("sni=sbm.example.org", uri.Query);
            Assert.Contains("path=%2F" + uri.Scheme, uri.Query);
        }
    }

    [Fact]
    public void ClientMatchesVerifiedMobileProfileWithTunDnsAndTls()
    {
        var user = User.Create("nima", 5, Now);
        using var doc = JsonDocument.Parse(Profiles.Client("sbm.example.org", user));
        var root = doc.RootElement;
        var inbounds = root.GetProperty("inbounds");
        Assert.Equal(2, inbounds.GetArrayLength());
        var tun = inbounds[0];
        Assert.Equal("tun", tun.GetProperty("type").GetString());
        Assert.Equal("tun-in", tun.GetProperty("tag").GetString());
        Assert.True(tun.GetProperty("auto_route").GetBoolean());
        Assert.True(tun.GetProperty("strict_route").GetBoolean());
        Assert.Equal(1400, tun.GetProperty("mtu").GetInt32());
        Assert.Equal(new[] { "172.19.0.1/30", "fdfe:dcba:9876::1/126" },
            tun.GetProperty("address").EnumerateArray().Select(x => x.GetString()!).ToArray());
        var mixed = inbounds[1];
        Assert.Equal("mixed", mixed.GetProperty("type").GetString());
        Assert.Equal("127.0.0.1", mixed.GetProperty("listen").GetString());
        Assert.Equal(2080, mixed.GetProperty("listen_port").GetInt32());
        var dns = root.GetProperty("dns");
        var servers = dns.GetProperty("servers");
        Assert.Equal("local", servers[0].GetProperty("type").GetString());
        Assert.Equal("local", servers[0].GetProperty("tag").GetString());
        var remote = servers[1];
        Assert.Equal("https", remote.GetProperty("type").GetString());
        Assert.Equal("remote", remote.GetProperty("tag").GetString());
        Assert.Equal("1.1.1.1", remote.GetProperty("server").GetString());
        Assert.Equal(443, remote.GetProperty("server_port").GetInt32());
        Assert.Equal("/dns-query", remote.GetProperty("path").GetString());
        Assert.Equal("proxy", remote.GetProperty("detour").GetString());
        Assert.True(remote.GetProperty("tls").GetProperty("enabled").GetBoolean());
        Assert.Equal("cloudflare-dns.com", remote.GetProperty("tls").GetProperty("server_name").GetString());
        Assert.Equal("remote", dns.GetProperty("final").GetString());
        var route = root.GetProperty("route");
        Assert.Equal("proxy", route.GetProperty("final").GetString());
        Assert.True(route.GetProperty("auto_detect_interface").GetBoolean());
        Assert.Equal("local", route.GetProperty("default_domain_resolver").GetString());
        var rules = route.GetProperty("rules");
        Assert.Equal(3, rules.GetArrayLength());
        Assert.Equal(53, rules[0].GetProperty("port").GetInt32());
        Assert.Equal("hijack-dns", rules[0].GetProperty("action").GetString());
        Assert.Equal("sniff", rules[1].GetProperty("action").GetString());
        Assert.Equal("dns", rules[2].GetProperty("protocol").GetString());
        Assert.Equal("hijack-dns", rules[2].GetProperty("action").GetString());
        Assert.Equal("info", root.GetProperty("log").GetProperty("level").GetString());
        Assert.True(root.GetProperty("log").GetProperty("timestamp").GetBoolean());
        var outbounds = root.GetProperty("outbounds");
        Assert.Equal(3, outbounds.GetArrayLength());
        Assert.Equal("selector", outbounds[0].GetProperty("type").GetString());
        Assert.Equal("proxy", outbounds[0].GetProperty("tag").GetString());
        Assert.Equal("vless", outbounds[0].GetProperty("default").GetString());
        Assert.Equal(new[] { "vless", "trojan" },
            outbounds[0].GetProperty("outbounds").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal(user.Uuid, outbounds[1].GetProperty("uuid").GetGuid());
        Assert.Equal(user.Password, outbounds[2].GetProperty("password").GetString());
        foreach (var outbound in outbounds.EnumerateArray().Skip(1))
        {
            Assert.Equal("sbm.example.org", outbound.GetProperty("server").GetString());
            Assert.Equal(443, outbound.GetProperty("server_port").GetInt32());
            Assert.True(outbound.GetProperty("tls").GetProperty("enabled").GetBoolean());
            Assert.False(outbound.GetProperty("tls").GetProperty("insecure").GetBoolean());
            Assert.Equal("sbm.example.org", outbound.GetProperty("tls").GetProperty("server_name").GetString());
            Assert.Equal("/" + outbound.GetProperty("type").GetString(),
                outbound.GetProperty("transport").GetProperty("path").GetString());
            Assert.Equal("ws", outbound.GetProperty("transport").GetProperty("type").GetString());
            Assert.Equal("sbm.example.org",
                outbound.GetProperty("transport").GetProperty("headers").GetProperty("Host").GetString());
        }
    }

    [Fact]
    public void ComposeExposesOnlyWebPortsAndNoSocket()
    {
        var compose = Assets.Read("compose.yaml");
        Assert.DoesNotContain("docker.sock", compose);
        Assert.DoesNotContain("internal: true", compose);
        Assert.DoesNotContain("ports:", compose.Split("  caddy:")[0]);
        Assert.DoesNotContain("10001", compose);
        Assert.DoesNotContain("10002", compose);
        Assert.Contains("443:443/tcp", compose);
        Assert.Equal(3, compose.Split("@sha256:").Length - 1);
        Assert.Contains("./sing-box-blue:/etc/sing-box:ro", compose);
        Assert.Contains("./sing-box-green:/etc/sing-box:ro", compose);
        Assert.Contains("stream_close_delay 5m", Assets.Read("Caddyfile"));
        Assert.Contains("OnUnitActiveSec=60s", Assets.Read("sbm-reconcile.timer"));
        Assert.Contains("sbm reconcile", Assets.Read("sbm-reconcile.service"));
    }

    [Fact]
    public void CaddyKeepsPathsAndWebsiteSeparate()
    {
        var text = Assets.Caddy("sbm.example.org");
        Assert.Contains("sbm.example.org {", text);
        Assert.Contains("reverse_proxy singbox:10001", text);
        Assert.Contains("reverse_proxy singbox:10002", text);
        Assert.Contains("header Upgrade websocket", text);
        Assert.DoesNotContain("handle_path", text);
        Assert.DoesNotContain("exports", text);
        Assert.DoesNotContain("sub/", text);
        Assert.Contains("file_server", text);
    }
}
