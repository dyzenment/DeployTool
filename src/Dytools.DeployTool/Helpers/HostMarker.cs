using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dytools.DeployTool.Helpers;

/// <summary>
/// A small file at the root of a box's deploy folder naming the box, written by `install-agent`.
///
/// It exists because incomingShare may list several addresses, tried in turn. A private address
/// such as 10.2.0.5 can belong to a different machine on whatever network the sender is on - a
/// home LAN, another VPN - so an address answering is not proof it is the right box. Reading this
/// file before delivering is.
///
/// A missing marker is not a failure: boxes installed before it existed have none, and refusing
/// them would break every existing fleet. It is reported, and re-running `install-agent` (which is
/// idempotent) writes it.
/// </summary>
public static class HostMarker
{
    public const string FileName = "host.json";

    public enum Verdict { Match, Missing, Mismatch }

    private sealed class Marker
    {
        [JsonPropertyName("names")]
        public List<string> Names { get; init; } = [];
    }

    /// <summary>Writes the marker into <paramref name="deployRoot"/> with every name this box is known by.</summary>
    public static void Write(string deployRoot)
    {
        var names = new[] { HostIdentity.Resolve(), Environment.MachineName }
            .Concat(HostIdentity.Describe()
                .Where(n => n.Source is "dns host name" or "fqdn")
                .Select(n => n.Value))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        File.WriteAllText(Path.Combine(deployRoot, FileName),
            JsonSerializer.Serialize(new Marker { Names = names }, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Whether the deploy folder at <paramref name="deployRoot"/> belongs to the server configured
    /// with <paramref name="hostname"/> (and <paramref name="serverName"/>). Matched the way
    /// HostIdentity matches: exact, or on the short name before the first dot.
    /// </summary>
    public static (Verdict Verdict, IReadOnlyList<string> Names) Check(string deployRoot, string? hostname, string serverName)
    {
        var path = Path.Combine(deployRoot, FileName);
        if (!File.Exists(path)) return (Verdict.Missing, []);

        List<string> names;
        try
        {
            names = JsonSerializer.Deserialize<Marker>(File.ReadAllText(path))?.Names ?? [];
        }
        catch (JsonException)
        {
            return (Verdict.Missing, []);
        }

        var wanted = new[] { hostname, serverName }.Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w!.Trim()).ToList();
        var match  = names.Any(n => wanted.Any(w =>
            n.Equals(w, StringComparison.OrdinalIgnoreCase) ||
            Short(n).Equals(Short(w), StringComparison.OrdinalIgnoreCase)));

        return (match ? Verdict.Match : Verdict.Mismatch, names);
    }

    private static string Short(string value) => value.Split('.', 2)[0];
}
