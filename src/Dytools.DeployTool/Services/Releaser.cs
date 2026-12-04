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
        var runFolder  = parsed.GetOptional("run");

        if (runFolder is not null)
            return ReleaseHere(runFolder, wait, discard);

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
    /// <c>release --run &lt;folder&gt;</c>: on the server itself, release or discard one held run by its
    /// folder. Needs no config and no share - incoming is the staging folder's sibling. This is
    /// what the release.cmd in a held run's folder calls.
    /// </summary>
    public static int ReleaseHere(string runFolder, int wait, bool discard)
    {
        var heldRun = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runFolder));
        var staging = Path.GetDirectoryName(heldRun);
        var root    = staging is null ? null : Path.GetDirectoryName(staging);
        var runId   = Path.GetFileName(heldRun);

        Console.WriteLine();
        if (staging is null || root is null ||
            !Path.GetFileName(staging).Equals(AgentLayout.StagingFolderName, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"  ✗ {heldRun} is not in a deploy staging folder.");
            return 1;
        }

        if (!File.Exists(Path.Combine(heldRun, DeployManifest.FileName)))
        {
            Console.WriteLine($"  ✗ {heldRun} holds no {DeployManifest.FileName} - not a held run.");
            return 1;
        }

        try
        {
            if (discard)
            {
                Directory.Delete(heldRun, recursive: true);
                Console.WriteLine($"  ✓ Discarded {runId}.");
                return 0;
            }

            var incoming = Path.Combine(root, AgentLayout.IncomingFolderName);
            if (!Directory.Exists(incoming))
            {
                Console.WriteLine($"  ✗ {incoming} does not exist - is the agent installed under {root}?");
                return 1;
            }

            var run = Release(heldRun, incoming, DateTimeOffset.UtcNow.AddSeconds(wait));
            Console.WriteLine(wait > 0
                ? $"  ✓ Released {runId} to {run} - the agent applies it in {wait / 60.0:0.#} min."
                : $"  ✓ Released {runId} to {run} - the agent applies it at its next poll.");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeployException)
        {
            Console.WriteLine($"  ✗ {ex.Message}");
            Console.WriteLine("    If a window or prompt is open inside the run's folder, close it or cd out, and retry.");
            return 1;
        }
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

        // Only meaningful while held; a released run is just a run.
        File.Delete(Path.Combine(heldRun, Propagator.ReleaseCmd));
        File.Delete(Path.Combine(heldRun, Propagator.ReleaseSh));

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
