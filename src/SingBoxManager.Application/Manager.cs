using SingBoxManager.Domain;

namespace SingBoxManager.Application;

public sealed class Manager(IStore store, IRuntime runtime, IExports exports, IBackup backup, TimeProvider clock)
{
    private DateTimeOffset Now => clock.GetUtcNow();
    public Snapshot State => store.Load() ?? throw new SbmException("Initialize the manager first.");
    public bool Initialized => store.Load() is not null;
    public IEnumerable<string> Logs() => store.History();

    public void Recover()
    {
        if (!runtime.Pending) return;
        var live = store.Load()?.Live(Now);
        if (!runtime.ExportsOnly || live == null || !runtime.Matches(live))
        {
            runtime.Restore(live);
            runtime.MarkExportsPending();
        }
        exports.Sync(live ?? new Snapshot("empty.invalid", []));
        runtime.Complete();
        store.Audit("recovery", "ok");
    }

    public void Install(string domain, string firstUser)
    {
        var host = Rules.Domain(domain);
        var prior = store.Load();
        if (prior != null && host != prior.Domain)
            throw new SbmException("Existing domain differs. Use domain set.");
        var state = prior ?? new Snapshot(host, [User.Create(firstUser, null, Now)]);
        Change(state, "install", prior == null);
        runtime.Probe(host);
    }

    public void Add(IEnumerable<string> names, int? days)
    {
        var state = State;
        var now = Now;
        var additions = names.Select(n => User.Create(n, days, now)).ToArray();
        if (additions.Length == 0) throw new SbmException("Provide at least one username.");
        Change(state with { Users = [.. state.Users, .. additions] }, "add");
    }

    public void Edit(string action, string name, int? days = null)
    {
        var state = State;
        var user = state.Find(name);
        var now = Now;
        User? updated = action switch
        {
            "enable" => user with { Enabled = true, Updated = now },
            "disable" => user with { Enabled = false, Updated = now },
            "renew" when days.HasValue => user.Renew(days.Value, now),
            "remove" => null,
            _ => throw new SbmException("Invalid operation or missing days.")
        };
        var users = state.Users.Where(u => u != user).ToList();
        if (updated != null) users.Add(updated);
        Change(state with { Users = users.ToArray() }, action);
    }

    public void SetDomain(string domain) => Change(State with { Domain = Rules.Domain(domain) }, "domain");
    public void Validate() => runtime.Validate(State.Live(Now));
    public void Rebuild() => Change(State, "rebuild", true);

    public void Reconcile()
    {
        var current = State;
        var live = current.Live(Now);
        if (!runtime.Matches(live)) Change(current, "reconcile");
        else exports.Sync(live);
        runtime.Maintain();
    }

    public void Doctor()
    {
        var live = State.Live(Now);
        if (!runtime.Matches(live)) throw new SbmException("Configuration drift. Run reconcile.");
        runtime.Validate(live);
        runtime.Probe(live.Domain);
    }

    public string Export(string name)
    {
        var current = State;
        var user = current.Find(name);
        if (!user.Active(Now)) throw new SbmException("User is disabled or expired.");
        var folder = exports.Write(current.Domain, user);
        store.Audit("export", "ok");
        return folder;
    }

    public string Backup(string password) => backup.Create(State, password);
    public void Restore(string file, string password, Action<string>? validateDomain = null)
    {
        var candidate = backup.Read(file, password).Checked();
        validateDomain?.Invoke(candidate.Domain);
        Change(candidate, "restore", true);
    }

    private void Change(Snapshot next, string action, bool force = false)
    {
        if (runtime.Pending) throw new SbmException("Recovery required.");
        var before = store.Load();
        var state = next.Checked();
        var live = state.Live(Now);
        var apply = force || !runtime.Matches(live);
        try
        {
            if (apply)
            {
                runtime.Stage(live, force);
                runtime.Activate();
            }
            store.Save(state, action);
        }
        catch
        {
            try
            {
                if (runtime.Pending)
                {
                    var prior = before?.Live(Now);
                    runtime.Restore(prior);
                    runtime.MarkExportsPending();
                    exports.Sync(prior ?? new Snapshot("empty.invalid", []));
                    runtime.Complete();
                }
                store.Audit(action, "failed");
            }
            catch
            {
                throw new SbmException("Recovery incomplete. Check runtime and retry reconcile.");
            }
            throw;
        }
        try
        {
            runtime.MarkExportsPending();
            exports.Sync(state.Live(Now));
            runtime.Complete();
        }
        catch
        {
            throw new SbmException("State committed. Run reconcile to finish cleanup and regenerate exports.");
        }
    }
}
