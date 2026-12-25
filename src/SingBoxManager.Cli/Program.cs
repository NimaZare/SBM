using Layout = SingBoxManager.Infrastructure.Layout;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SingBoxManager.Application;
using SingBoxManager.Domain;
using SingBoxManager.Infrastructure;
using Spectre.Console;
using System.CommandLine;
using System.Security.Cryptography;
using System.Text;

var sandbox = new Option<bool>("--sandbox") { Recursive = true, Description = "Use a local test database and simulated services." };
var version = typeof(Manager).Assembly.GetName().Version!.ToString(3);
var root = new RootCommand($"Sing-box Manager {version}") { sandbox };

Group(root, "about", "Show project credits and website.").SetAction(_ =>
{
    AnsiConsole.Write(new Panel(new Markup(
        $"[bold aqua]SBM[/]  [bold]Sing-box Manager[/]  [grey]v{version}[/]\n\n" +
        "Created and developed by [bold yellow]Nima Zare[/]\n" +
        "[underline aqua]https://nimazare.ir/[/]"))
        .Border(BoxBorder.Rounded).BorderColor(Color.Aqua).Padding(2, 1));
});

int Execute(ParseResult parse, Action<Manager, ServiceProvider, bool> perform)
{
    try
    {
        var local = parse.GetValue(sandbox);
        if (!local && parse.CommandResult.Command.Name == "demo") throw new SbmException("Use --sandbox demo.");
        if (!local) Installer.RequireHost();
        var localData = local ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create) : "";
        if (local && !Path.IsPathFullyQualified(localData))
            throw new SbmException("A local profile directory is required for sandbox mode.");
        var paths = local ? Layout.Local(Path.Combine(localData, "SBM", "sandbox-v1")) : Layout.Server;
        if (local) Console.WriteLine("Sandbox | simulated services | " + paths.Data);
        using var upgradeGate = local ? null : UpgradeGate.Enter(false);
        using var operation = paths.Acquire();
        var services = new ServiceCollection()
            .AddSingleton(paths).AddSingleton(TimeProvider.System)
            .AddSingleton<Vault>().AddSingleton<IStore, SqliteStore>()
            .AddSingleton<IBackup, Backups>().AddSingleton<IExports, Exports>()
            .AddSingleton<IRuntime, FileRuntime>().AddSingleton<Manager>()
            .AddLogging();
        if (local) services.AddSingleton<IServiceDriver, SandboxDriver>();
        else services.AddSingleton<ICommandRunner, ProcessRunner>().AddSingleton<DockerDriver>()
            .AddSingleton<IServiceDriver>(s => s.GetRequiredService<DockerDriver>()).AddSingleton<Installer>();
        using var provider = services.BuildServiceProvider();
        var manager = provider.GetRequiredService<Manager>();
        manager.Recover();
        perform(manager, provider, local);
        return 0;
    }
    catch (SbmException error) { Console.Error.WriteLine(error.Message); }
    catch (CryptographicException) { Console.Error.WriteLine("Key, passphrase or encrypted data is invalid."); }
    catch (Exception error) { Console.Error.WriteLine("Operation failed. " + error.GetType().Name); }
    return 1;
}

Command Group(Command parent, string name, string help)
{
    var cmd = new Command(name, help);
    parent.Subcommands.Add(cmd);
    return cmd;
}

void ActionFor(Command cmd, Action<Manager, ServiceProvider, bool, ParseResult> action)
{
    cmd.SetAction(parse => Execute(parse, (manager, services, local) => action(manager, services, local, parse)));
}

void Simple(Command parent, string name, string description, Action<Manager> task) =>
    ActionFor(Group(parent, name, description), (manager, _, _, _) => task(manager));

static void ShowUsers(IEnumerable<User> users)
{
    var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Aqua).AddColumns("[bold aqua]User[/]", "[bold]Status[/]", "[bold]Expires UTC[/]");
    foreach (var user in users)
        table.AddRow(user.Name, user.Status(DateTimeOffset.UtcNow) switch { "Active" => "[green]Active[/]", "Disabled" => "[red]Disabled[/]", _ => "[yellow]Expired[/]" }, user.Expires?.UtcDateTime.ToString("u") ?? "Unlimited");
    AnsiConsole.Write(table);
}

static string ReadPassword()
{
    if (Console.IsInputRedirected) throw new SbmException("A terminal is required.");
    Console.Write("Backup passphrase: ");
    var result = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace && result.Length > 0) result.Length--;
        else if (!char.IsControl(key.KeyChar))
        {
            if (result.Length == 1024) throw new SbmException("Passphrase exceeds 1024 characters.");
            result.Append(key.KeyChar);
        }
    }
    Console.WriteLine();
    return result.ToString();
}

static void Output(Manager manager, string name)
{
    var dir = manager.Export(name);
    foreach (var link in Profiles.Links(manager.State.Domain, manager.State.Find(name))) Console.WriteLine(link);
    Console.WriteLine(Path.Combine(dir, "sing-box.json"));
}

ActionFor(Group(root, "demo", "Create an isolated example with two users."), (m, _, local, _) =>
{
    if (!m.Initialized) m.Install("demo.example.org", "alpha");
    if (m.State.Users.All(u => u.Name != "guest")) m.Add(["guest"], 30);
    m.Reconcile();
    m.Doctor();
    ShowUsers(m.State.Users);
    foreach (var user in m.State.Live(DateTimeOffset.UtcNow).Users) Output(m, user.Name);
});

var upgrade = Group(root, "upgrade", "Upgrade automatically to the latest stable version or supply a local ZIP.");
var package = new Argument<string?>("package") { Arity = ArgumentArity.ZeroOrOne };
upgrade.Arguments.Add(package);
upgrade.SetAction(parse => { try { if (parse.GetValue(sandbox)) throw new SbmException("Upgrade is unavailable in sandbox mode."); Upgrader.Run(parse.GetValue(package)); return 0; } catch (Exception e) { Console.Error.WriteLine(e is SbmException ? e.Message : "Upgrade failed: " + e.GetType().Name); return 1; } });

ActionFor(Group(root, "upgrade-apply", "Internal release migration hook."), (m, services, local, _) =>
{
    if (local || Environment.GetEnvironmentVariable("SBM_UPGRADE_CHILD") != "1")
        throw new SbmException("Use sbm upgrade.");
    m.Reconcile();
    services.GetRequiredService<Installer>().ApplyUpgradeUnits();
    m.Doctor();
});

var install = Group(root, "install", "Initialize the host and first user.");
var domain = new Option<string?>("--domain");
var first = new Option<string>("--user") { DefaultValueFactory = _ => "alpha" };
install.Options.Add(domain);
install.Options.Add(first);
ActionFor(install, (m, services, local, result) =>
{
    var value = result.GetValue(domain);
    if (value is null && m.Initialized) value = m.State.Domain;
    if (value is null)
    {
        Console.Write("Domain: ");
        value = Console.ReadLine();
    }
    var host = Rules.Domain(value ?? "");
    var name = Rules.Name(result.GetValue(first)!);
    if (m.Initialized && m.State.Domain != host) throw new SbmException("Use domain set to change the existing domain.");
    if (!local)
    {
        services.GetRequiredService<Installer>().Prepare(host, m.Initialized);
        if (m.Initialized && services.GetRequiredService<IRuntime>().Matches(m.State.Live(DateTimeOffset.UtcNow)))
            services.GetRequiredService<DockerDriver>().EnsureRunning();
    }
    m.Install(host, name);
    if (!local) services.GetRequiredService<Installer>().Schedule();
    AnsiConsole.MarkupLine("[bold green]OK[/]  Installation verified.");
    if (m.State.Users.Any(u => u.Name == name && u.Active(DateTimeOffset.UtcNow))) Output(m, name);
});

ActionFor(Group(root, "status", "Check runtime and show account counts."), (m, _, local, _) =>
{
    var state = m.State;
    var now = DateTimeOffset.UtcNow;
    var active = state.Live(now).Users.Length;
    var disabled = state.Users.Count(u => !u.Enabled);
    var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Aqua)
        .AddColumns($"[bold aqua]SBM  v{version}[/]", "[bold]Service status[/]");
    table.AddRow("Domain", Markup.Escape(state.Domain));
    table.AddRow("Accounts", $"[green]{active} active[/] / {state.Users.Length} total");
    table.AddRow("Inactive", $"{disabled} disabled   {state.Users.Length - active - disabled} expired");
    try { m.Doctor(); }
    catch
    {
        table.AddRow("Health", "[bold red]FAILED[/]");
        AnsiConsole.Write(table);
        throw;
    }
    table.AddRow("Health", "[bold green]PASSED[/]");
    table.AddRow("Configuration", "[green]Verified[/]");
    table.AddRow("Origin", local ? "[yellow]Simulated[/]" : "[green]TLS + WebSocket OK[/]");
    AnsiConsole.Write(table);
});
ActionFor(Group(root, "public-check", "Check public DNS, HTTPS and both WebSocket endpoints (including CDN)."), (m, sp, local, _) => { if (local) throw new SbmException("Production only."); sp.GetRequiredService<DockerDriver>().ProbePublic(m.State.Domain); AnsiConsole.MarkupLine("[bold green]OK[/]  Public HTTPS and WebSocket checks passed."); });
Simple(root, "doctor", "Check configuration and services.", m => { m.Doctor(); AnsiConsole.MarkupLine("[bold green]OK[/]  Checks passed."); });
Simple(root, "logs", "Show the last 100 management operations.", m =>
{
    foreach (var line in m.Logs()) Console.WriteLine(line);
});
Simple(root, "reconcile", "Apply expiry and repair local configuration drift.", m => m.Reconcile());
var config = Group(root, "config", "Manage service configuration.");
Simple(config, "validate", "Validate generated files.", m => { m.Validate(); AnsiConsole.MarkupLine("[bold green]OK[/]  Valid."); });
Simple(config, "rebuild", "Rebuild and restart the core.", m => m.Rebuild());
var hostGroup = Group(root, "domain", "Manage the public host.");
Simple(hostGroup, "show", "Show domain.", m => Console.WriteLine(m.State.Domain));
var set = Group(hostGroup, "set", "Change the domain and refresh all exports.");
var newHost = new Argument<string>("domain");
set.Arguments.Add(newHost);
ActionFor(set, (m, _, local, p) =>
{
    var host = Rules.Domain(p.GetValue(newHost)!);
    if (!local) Installer.CheckDns(host);
    m.SetDomain(host);
});

var users = Group(root, "user", "Manage users.");
Simple(users, "list", "List all accounts.", m => ShowUsers(m.State.Users));
var add = Group(users, "add", "Create one or more accounts in a single operation.");
var names = new Argument<string[]>("names") { Arity = ArgumentArity.OneOrMore };
var days = new Option<int?>("--days");
add.Arguments.Add(names);
add.Options.Add(days);
ActionFor(add, (m, _, _, p) =>
{
    var selected = p.GetValue(names)!;
    m.Add(selected, p.GetValue(days));
    foreach (var n in selected) Output(m, n);
});
foreach (var verb in new[] { "info", "disable", "enable", "remove", "renew", "export" })
{
    var cmd = Group(verb == "export" ? root : users, verb, verb + " a user");
    var name = new Argument<string>("name");
    var duration = new Option<int>("--days") { Required = true };
    var confirm = new Option<bool>("--confirm") { Required = true };
    cmd.Arguments.Add(name);
    if (verb == "renew") cmd.Options.Add(duration);
    if (verb == "remove") cmd.Options.Add(confirm);
    ActionFor(cmd, (m, _, _, p) =>
    {
        var n = Rules.Name(p.GetValue(name)!);
        if (verb == "export") Output(m, n);
        else if (verb == "info") ShowUsers([m.State.Find(n)]);
        else
        {
            if (verb == "remove" && !p.GetValue(confirm)) throw new SbmException("Confirmation required.");
            m.Edit(verb, n, verb == "renew" ? p.GetValue(duration) : null);
            AnsiConsole.MarkupLine("[bold green]OK[/]  Saved.");
        }
    });
}
var backups = Group(root, "backup", "Encrypted logical backups.");
Simple(backups, "create", "Back up accounts and settings.", m =>
{
    var pass = ReadPassword();
    if (pass != ReadPassword()) throw new SbmException("Passwords differ.");
    Console.WriteLine(m.Backup(pass));
});
var restore = Group(backups, "restore", "Replace users and domain from a backup.");
var file = new Argument<string>("file");
var yes = new Option<bool>("--confirm") { Required = true };
restore.Arguments.Add(file);
restore.Options.Add(yes);
ActionFor(restore, (m, _, local, p) =>
{
    if (!p.GetValue(yes)) throw new SbmException("Confirmation required.");
    m.Restore(p.GetValue(file)!, ReadPassword(), local ? null : Installer.CheckDns);
    AnsiConsole.MarkupLine("[bold green]OK[/]  Restored.");
});
ActionFor(Group(root, "update", "Refresh pinned images and apply the bundled configuration."), (m, sp, local, _) =>
{
    if (!local) sp.GetRequiredService<DockerDriver>().Pull();
    m.Rebuild();
    Console.WriteLine("Bundled version applied.");
});
if (args.Length == 0 && !Console.IsInputRedirected && !Console.IsOutputRedirected)
{
    var selection = AnsiConsole.Prompt(new SelectionPrompt<string>()
        .Title($"[bold aqua]SBM v{version}[/]  Choose an action")
        .AddChoices("Status", "Doctor", "Upgrade to latest (sbm upgrade)", "All commands", "Exit"));
    if (selection == "Exit") return 0;
    args = [selection switch
    {
        "Status" => "status", "Doctor" => "doctor", "Upgrade to latest (sbm upgrade)" => "upgrade", _ => "--help"
    }];
}
return root.Parse(args.Length == 0 ? ["--help"] : args).Invoke();
