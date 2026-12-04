using System.Text.Json;
using Dytools.DeployTool.Helpers;
using Dytools.DeployTool.Models.Config;
using Dytools.DeployTool.Models.Manifest;
using Dytools.DeployTool.Resolvers;

namespace Dytools.DeployTool.Services;

/// <summary>
/// The second half of `ship --hold`: lists held runs, releases one into the servers' incoming
/// folders, or discards it.
///
/// A held run is a complete run folder sitting in a server's staging folder, which the agent
/// never reads. Releasing re-stamps its notBeforeUtc from the moment of release and makes the
/// same atomic move into incoming that an unheld delivery makes - nothing else differs, so a
/// released run is indistinguishable from one shipped without --hold.
/// </summary>
public static class Releaser
{
    public static async Task<int> RunAsync(string[] args)
    {
        var parsed     = Args.Parse(args);
        var runId      = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : null;
        var configPath = parsed.GetOptional("config") ?? "deploy-config.json";
        var discard    = parsed.GetOptionalBool("discard") ?? false;
        var wait       = Math.Max(0, parsed.GetOptionalInt("wait") ?? 0);
        var srv        = CommitDirectives.FromValues(null, null, null, parsed.GetOptional("srv"));

        if (!File.Exists(configPath))
        {
            Console.WriteLine($"\n  ✗ No such config file: {configPath}");
            return 1;
        }

        var config = JsonSerializer.Deserialize<DeployConfig>(await File.ReadAllTextAsync(configPath), JsonOptions.Default);
        if (config is null || config.Servers.Count == 0)
        {
            Console.WriteLine($"\n  ✗ {configPath} has no servers[] to release to.");
            return 1;
        }

        var servers = config.Servers.Where(s => srv.MatchesSrv(s.Name, s.Hostname)).ToList();
        if (servers.Count == 0)
        {
            Console.WriteLine("\n  ✗ --srv matched no servers.");
            return 1;
        }

        var keepRuns = config.Rollout?.KeepRuns ?? 5;
        var ok       = true;
        var found    = false;

        Console.WriteLine();
        Console.WriteLine(runId is null
            ? "  Held runs:"
            : discard ? $"  Discarding {runId}:" : $"  Releasing {runId}{(wait > 0 ? $" to apply in {wait}s" : string.Empty)}:");

        foreach (var server in servers)
        {
            Console.WriteLine($"\n  → {server.Name}");
            try
            {
                using var folders = Propagator.OpenDeployFolders(
                    server.Name, server.Hostname, server.IncomingShares, server.Username, server.Password);

                if (runId is null)
                {
                    var held = HeldRuns(folders.Staging);
                    found |= held.Count > 0;
                    Console.WriteLine(held.Count == 0 ? "      (none)" : string.Join('\n', held.Select(h => $"      {h}")));
                    continue;
                }

                var heldRun = Path.Combine(folders.Staging, runId);
                if (!File.Exists(Path.Combine(heldRun, DeployManifest.FileName)))
                {
                    Console.WriteLine("      – not held here.");
                    continue;
                }
                found = true;

                if (discard)
                {
                    FileHelper.TryDeleteDirectory(heldRun);
                    Console.WriteLine("      ✓ Discarded.");
                    continue;
                }

                var run = Release(heldRun, folders.Incoming, DateTimeOffset.UtcNow.AddSeconds(wait));
                Propagator.Prune(folders.Incoming, keepRuns);
                Console.WriteLine($"      ✓ Released to {run}");
            }
            catch (Exception ex)
            {
                ok = false;
                Console.WriteLine($"      ✗ {ex.Message}");
            }
        }

        if (runId is not null && !found && ok)
        {
            Console.WriteLine($"\n  ✗ {runId} is not held on any selected server.");
            return 1;
        }

        Console.WriteLine();
        return ok ? 0 : 1;
    }

    /// <summary>
    /// Re-stamps the held manifest's notBeforeUtc and moves the run into incoming. Returns the
    /// run folder's new path. Public for tests: the share here is just a folder.
    /// </summary>
    public static string Release(string heldRun, string incoming, DateTimeOffset notBeforeUtc)
    {
        var runId = Path.GetFileName(heldRun.TrimEnd('\\', '/'));
        var run   = Path.Combine(incoming, runId);

        if (Directory.Exists(run))
            throw new DeployException($"{run} already exists; refusing to overwrite a run the agent may be applying.");

        var manifestPath = Path.Combine(heldRun, DeployManifest.FileName);
        var manifest     = JsonSerializer.Deserialize<DeployManifest>(File.ReadAllText(manifestPath), JsonOptions.Read)
                           ?? throw new DeployException($"{manifestPath} could not be read.");

        var released = new DeployManifest
        {
            RunId        = manifest.RunId,
            CommitSha    = manifest.CommitSha,
            Primary      = manifest.Primary,
            Server       = manifest.Server,
            CreatedUtc   = manifest.CreatedUtc,
            NotBeforeUtc = notBeforeUtc,
            Steps        = manifest.Steps
        };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(released, JsonOptions.Write));

        // The same atomic handoff an unheld delivery makes.
        Directory.Move(heldRun, run);
        return run;
    }

    /// <summary>Complete runs waiting in a staging folder, oldest first.</summary>
    public static List<string> HeldRuns(string staging) =>
        !Directory.Exists(staging)
            ? []
            : Directory.GetDirectories(staging)
                .Where(d => File.Exists(Path.Combine(d, DeployManifest.FileName)))
                .Select(Path.GetFileName)
                .OfType<string>()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

}
