using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SingBoxManager.Domain;

public sealed class SbmException(string message) : Exception(message);

public static partial class Rules
{
    [GeneratedRegex(@"\A[a-z][a-z0-9_-]{0,31}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Username();

    [GeneratedRegex(@"\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])\z")]
    private static partial Regex Device();

    [GeneratedRegex(@"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}\z")]
    private static partial Regex Host();

    public static bool ValidName(string value) =>
        value is not null && Username().IsMatch(value) && !Device().IsMatch(value);

    public static string Name(string value) =>
        ValidName(value)
            ? value : throw new SbmException("Invalid username. Use lowercase ASCII, digits, _ or - and start with a letter.");

    public static string Domain(string value)
    {
        var domain = value?.ToLowerInvariant();
        return domain is { Length: <= 253 } && Host().IsMatch(domain) && !IPAddress.TryParse(domain, out _)
            ? domain : throw new SbmException("A valid DNS name is required.");
    }

    public static DateTimeOffset Until(DateTimeOffset start, int days) =>
        days is >= 1 and <= 3650 && start <= DateTimeOffset.MaxValue.AddDays(-days)
            ? start.AddDays(days) : throw new SbmException("Days must be between 1 and 3650.");
}

public sealed record User(string Name, Guid Uuid, string Password, bool Enabled,
    DateTimeOffset? Expires, DateTimeOffset Created, DateTimeOffset Updated)
{
    public static User Create(string name, int? days, DateTimeOffset now) =>
        new(Rules.Name(name), Guid.NewGuid(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), true,
            days.HasValue ? Rules.Until(now, days.Value) : null, now, now);

    public bool Active(DateTimeOffset now) => Enabled && (Expires is null || Expires > now);
    public string Status(DateTimeOffset now) => !Enabled ? "Disabled" : Active(now) ? "Active" : "Expired";

    public User Renew(int days, DateTimeOffset now) => this with
    {
        Expires = Rules.Until(Expires > now ? Expires.Value : now, days),
        Updated = now
    };

    public override string ToString() => Name;
}

public sealed record Snapshot(string Domain, User[] Users)
{
    public User Find(string name) => Users.SingleOrDefault(u => u.Name == Rules.Name(name))
        ?? throw new SbmException("Unknown user.");

    public Snapshot Checked()
    {
        if (Rules.Domain(Domain) != Domain || Users is null || Users.Any(u => u is null ||
            Rules.Name(u.Name) != u.Name || u.Uuid == Guid.Empty || u.Password is not { Length: 64 } ||
            !u.Password.All(char.IsAsciiHexDigit)) ||
            Users.DistinctBy(u => u.Name).Count() != Users.Length ||
            Users.DistinctBy(u => u.Uuid).Count() != Users.Length ||
            Users.DistinctBy(u => u.Password).Count() != Users.Length)
            throw new SbmException("Invalid or duplicate user data.");
        return this with { Users = Users.OrderBy(u => u.Name, StringComparer.Ordinal).ToArray() };
    }

    public Snapshot Live(DateTimeOffset now) => this with { Users = Users.Where(u => u.Active(now)).ToArray() };
}
