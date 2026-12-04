using System.Text.Json;
using Dytools.DeployTool.Helpers;
using Dytools.DeployTool.Models.Config;
using Dytools.DeployTool.Models.Manifest;
using Dytools.DeployTool.Models.Plan;
using Dytools.DeployTool.Resolvers;

namespace Dytools.DeployTool.Services;

/// <summary>
/// `dytools-deploy ship`: delivers a project you have already built to chosen servers, through
/// the same run folder and agent a CI rollout uses. No git, no build, no tests - the hand path for
/// "I have built Web, put it on S2".
///
/// The steps come from the project's server-scoped targets in deploy-config.json, exactly as a CI
/// run would plan them, so a shipped run is applied identically. Delivery is Propagator's, unchanged:
/// stage, write manifest, ship this tool, atomic move into incoming. With --hold the run stops in the
/// server's staging folder, which its agent never reads, until `release`.
/// </summary>
public static class Shipper
{
    public static async Task<int> RunAsync(string[] args)
    {
        var parsed     = Args.Parse(args);
        var project    = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : null;
        var from       = parsed.GetOptional("from");
        var srv        = parsed.GetOptional("srv");
        var configPath = parsed.GetOptional("config") ?? "deploy-config.json";
        var hold       = parsed.GetOptionalBool("hold") ?? false;
        var wait       = parsed.GetOptionalInt("wait");
        var runIdArg   = parsed.GetOptional("run-id");
        var compress   = parsed.GetOptionalBool("compress") ?? false;

        if (project is null || string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(srv))
        {
            Console.WriteLine("\n  Usage: dytools-deploy ship <project> --from <published folder> --srv <servers> " +
                "[--config <path>] [--wait <seconds> | --hold] [--compress] [--run-id <id>]");
            return 1;
        }

        if (hold && wait.HasValue)
        {
            Console.WriteLine("\n  ✗ --hold and --wait cannot be combined: a held run is timed when it is released " +
                "(dytools-deploy release <runId> --wait <seconds>).");
            return 1;
        }

        from = Path.GetFullPath(from);
        if (!Directory.Exists(from) || !Directory.EnumerateFileSystemEntries(from).Any())
        {
            Console.WriteLine($"\n  ✗ {from} does not exist or is empty.");
            return 1;
        }

        if (!File.Exists(configPath))
        {
            Console.WriteLine($"\n  ✗ No such config file: {configPath}");
            return 1;
        }

        var config = JsonSerializer.Deserialize<DeployConfig>(await File.ReadAllTextAsync(configPath), JsonOptions.Default)
            ?? throw new DeployException($"Could not parse {configPath}.");

        // A caller that wants to refer to the run afterwards (to release a held one) may name it.
        if (runIdArg is not null && (runIdArg.Length == 0 || !runIdArg.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            Console.WriteLine($"\n  ✗ --run-id may only hold letters, digits, '-' and '_': {runIdArg}");
            return 1;
        }

        var runId = runIdArg ?? $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-manual";

        RolloutPlan plan;
        try
        {
            plan = Plan(runId, project, CommitDirectives.FromValues(null, null, null, srv), config,
                Path.GetDirectoryName(Path.GetFullPath(configPath))!, Math.Max(0, wait ?? 0));
        }
        catch (DeployException ex)
        {
            Console.WriteLine($"\n  ✗ {ex.Message}");
            return 1;
        }

        var steps = plan.SelectedPeers.First().Steps;
        var name  = steps[0].Project;

        Console.WriteLine();
        Console.WriteLine("═══════════════════════════════════════════════════════════════");
        Console.WriteLine($"  DeployTool ship  {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        Console.WriteLine($"  Run ID:   {runId}");
        Console.WriteLine($"  Project:  {name}  from {from}");
        Console.WriteLine($"  Servers:  {string.Join(", ", plan.SelectedPeers.Select(p => p.ServerName))}");
        Console.WriteLine($"  Copy:     {(compress ? "compressed (one zip per project, expanded by the agent)" : "file by file")}");
        Console.WriteLine($"  When:     {(hold ? "held until released" : plan.WaitSeconds == 0 ? "as soon as the agent polls" : $"in {plan.WaitSeconds}s")}");
        foreach (var step in steps)
            Console.WriteLine($"            {step.Label}");
        Console.WriteLine("═══════════════════════════════════════════════════════════════");

        // A folder that holds no <project>.dll is far more likely the wrong folder than a build
        // with a different assembly name - say so before it reaches a server, but let it through.
        if (!File.Exists(Path.Combine(from, $"{name}.dll")) && !File.Exists(Path.Combine(from, $"{name}.exe")))
            Console.WriteLine($"\n  ! {from} has no {name}.dll - check this is the published output.");

        var stagingRoot = Path.Combine(Path.GetTempPath(), "DeployTool", "ship", runId);
        try
        {
            FileHelper.CopyDirectory(from, Path.Combine(stagingRoot, ArtifactPath(name).Replace('/', Path.DirectorySeparatorChar)));

            var results = Propagator.Propagate(plan, stagingRoot, config.Rollout?.KeepRuns ?? 5, DateTimeOffset.Now, hold, compress);
            var ok      = results.All(r => r.Success);

            if (ok && hold)
                Console.WriteLine(
                    $"\n  Held. Release it with:  dytools-deploy release {runId} --config {configPath} [--wait <seconds>]" +
                    $"\n  Or drop it with:        dytools-deploy release {runId} --config {configPath} --discard" +
                    $"\n  Or on the server itself, in deploy\\staging\\{runId}:" +
                    $"\n                          release.cmd   (or: release.cmd 10  to apply in 10 min,  release.cmd discard)");

            Console.WriteLine(ok ? "\n  ✓ Shipped.\n" : "\n  ✗ Not every server received the run - see above.\n");
            return ok ? 0 : 1;
        }
        finally
        {
            FileHelper.TryDeleteDirectory(stagingRoot);
        }
    }

    /// <summary>
    /// The run as Propagator expects it: this machine as the (empty) sender, and every server the
    /// srv patterns select given the project's server-scoped steps, all reading one artifact folder.
    /// Pure, so it is tested without a share.
    /// </summary>
    public static RolloutPlan Plan(
        string runId, string projectName, CommitDirectives srv, DeployConfig config, string repoRoot, int waitSeconds)
    {
        var projectConfig = config.Projects.FirstOrDefault(p => p.Name.Equals(projectName, StringComparison.OrdinalIgnoreCase))
            ?? throw new DeployException(
                $"No project '{projectName}' in deploy-config.json. Known: {string.Join(", ", config.Projects.Select(p => p.Name))}.");

        if (config.Servers.Count == 0)
            throw new DeployException("ship needs servers[] in deploy-config.json to deliver to.");

        var name    = projectConfig.Name;
        var folder  = Path.Combine(repoRoot, config.ProjectsFolder, name);
        var project = new DiscoveredProject
        {
            Name           = name,
            Folder         = folder,
            RelativeFolder = Path.Combine(config.ProjectsFolder, name),
            CsprojPath     = Path.Combine(folder, $"{name}.csproj"),
            AssemblyName   = name,
            Config         = projectConfig
        };

        // Server-scoped only: a Velopack upload is not something done "to a server", and a
        // prebuilt folder is not a release to package.
        var serverTargets = projectConfig.Targets.Where(t => t.Type is DeployType.Iis or DeployType.Folder).ToList();
        if (serverTargets.Count == 0)
            throw new DeployException($"'{name}' has no IIS or folder targets - nothing to apply on a server.");

        if (serverTargets.Select(t => BuildVariant.Key(t.Build)).Distinct().Count() > 1)
            Console.WriteLine($"  ! '{name}' targets use different build settings; every one gets the same --from folder.");

        var steps = serverTargets.Select(t => ApplyStepBuilder.Build(project, t, config, ArtifactPath(name))).ToList();

        var plans = new List<ServerPlan>
        {
            new() { ServerName = $"{HostIdentity.Resolve()} (ship)", IsSelf = true, Selected = false, ApplyViaAgent = false }
        };
        plans.AddRange(config.Servers.Select(server =>
        {
            var selected = srv.MatchesSrv(server.Name, server.Hostname);
            return new ServerPlan
            {
                ServerName     = server.Name,
                Hostname       = server.Hostname,
                Selected       = selected,
                IncomingShares = server.IncomingShares,
                ShareUsername = server.Username,
                SharePassword = server.Password,
                Steps         = selected ? steps : []
            };
        }));

        if (!plans.Any(p => !p.IsSelf && p.Selected))
            throw new DeployException(
                $"--srv matched no servers. Configured: {string.Join(", ", config.Servers.Select(s => s.Name))}.");

        return new RolloutPlan
        {
            RunId       = runId,
            CommitSha   = "manual",
            WaitSeconds = waitSeconds,
            Selection   = new PlanSelection { Projects = [name], Reason = "ship" },
            ServerPlans = plans
        };
    }

    private static string ArtifactPath(string projectName) => $"artifacts/{projectName}";
}
