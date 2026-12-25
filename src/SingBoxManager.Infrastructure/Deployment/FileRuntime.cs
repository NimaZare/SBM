namespace SingBoxManager.Infrastructure;

public static class Assets
{
    public static string Read(string name)
    {
        using var stream = typeof(Assets).Assembly.GetManifestResourceStream(name)
            ?? throw new SbmException("Deployment asset missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    public static string Caddy(string domain) => Read("Caddyfile").Replace("__DOMAIN__", Rules.Domain(domain));
}

public interface IServiceDriver
{
    void Check(string config, string caddy);
    void Apply(string host, bool core, bool web, bool recreate);
    void Stop();
    void Probe(string host);
    bool Matches(string config, string caddy) => true;
    void Maintain() { }
}

public sealed class SandboxDriver : IServiceDriver
{
    public int Restarts { get; private set; }
    public int WebRestarts { get; private set; }
    public bool FailNext { get; set; }
    public bool FailValidation { get; set; }
    public void Check(string config, string caddy)
    {
        using var document = JsonDocument.Parse(config);
        if (FailValidation || document.RootElement.GetProperty("inbounds").GetArrayLength() != 2 ||
            caddy.Contains("__DOMAIN__")) throw new SbmException("Sandbox validation failed.");
    }
    public void Apply(string host, bool core, bool web, bool recreate)
    {
        if (core) Restarts++;
        if (web) WebRestarts++;
        Probe(host);
    }
    public void Stop() { }
    public void Probe(string host)
    {
        if (!FailNext) return;
        FailNext = false;
        throw new SbmException("Sandbox health check failed.");
    }
}

public sealed class FileRuntime(Layout paths, IServiceDriver driver) : IRuntime
{
    private sealed record Plan(string Host, string Core, string Caddy, string Site, string Compose,
        bool ChangeCore, bool ChangeWeb, bool Recreate);
    private Plan? next;
    public bool Pending => File.Exists(paths.Journal);
    public bool ExportsOnly => SafeFiles.Same(paths.Journal, "exports-v1");
    public void MarkExportsPending() => SafeFiles.Write(paths.Journal, "exports-v1");
    private Plan Build(Snapshot live, bool force)
    {
        var config = Profiles.Server(live);
        var web = Assets.Caddy(live.Domain);
        var compose = Assets.Read("compose.yaml");
        var site = Assets.Read("index.html");
        var recreate = !SafeFiles.Same(paths.Compose, compose);
        LocalFiles.PrivateFile(paths.Core);
        return new Plan(live.Domain, config, web, site, compose,
            force || recreate || !SafeFiles.Same(paths.Core, config) || !driver.Matches(config, web),
            recreate || !SafeFiles.Same(paths.Caddy, web) || !SafeFiles.Same(paths.Site, site), recreate);
    }

    public bool Matches(Snapshot live) => Build(live, false) is { ChangeCore: false, ChangeWeb: false };
    public void Validate(Snapshot live) => driver.Check(Profiles.Server(live), Assets.Caddy(live.Domain));
    public void Stage(Snapshot live, bool force)
    {
        next = Build(live, force);
        driver.Check(next.Core, next.Caddy);
        SafeFiles.Write(paths.Journal, "pending-v1");
    }

    public void Activate()
    {
        var plan = next ?? throw new SbmException("No staged operation.");
        if (plan.Recreate) SafeFiles.Write(paths.Compose, plan.Compose);
        if (plan.ChangeCore) SafeFiles.Write(paths.Core, plan.Core);
        if (plan.ChangeWeb)
        {
            SafeFiles.Write(paths.Caddy, plan.Caddy);
            SafeFiles.Write(paths.Site, plan.Site);
        }
        driver.Apply(plan.Host, plan.ChangeCore, plan.ChangeWeb, plan.Recreate);
    }

    public void Restore(Snapshot? previous)
    {
        if (previous == null)
        {
            if (File.Exists(paths.Compose))
            {
                if (!SafeFiles.Same(paths.Compose, Assets.Read("compose.yaml")))
                    throw new SbmException("Unexpected Compose file during recovery.");
                driver.Stop();
            }
            foreach (var file in new[] { paths.Core, paths.Caddy, paths.Site, paths.Compose, Path.Combine(paths.Config, "caddy", "active.Caddyfile"), Path.Combine(paths.Config, "sing-box-blue", "config.json"), Path.Combine(paths.Config, "sing-box-green", "config.json"), Path.Combine(paths.Config, "drain-until") }) File.Delete(file);
            return;
        }
        var prior = Build(previous, true);
        next = prior with { ChangeWeb = prior.ChangeWeb || next is null || next.ChangeWeb };
        Activate();
    }
    public void Complete()
    {
        File.Delete(paths.Journal);
        next = null;
    }
    public void Probe(string domain) => driver.Probe(domain);
    public void Maintain() => driver.Maintain();
}
