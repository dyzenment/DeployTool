using System.Reflection;
using System.Text.Json;
using Dytools.DeployTool.Helpers;
using Dytools.DeployTool.Models.Manifest;
using Dytools.DeployTool.Models.Plan;
using Dytools.DeployTool.Models.Reporting;

namespace Dytools.DeployTool.Services;

/// <summary>
/// Hands each peer its run folder, after the primary has already applied its own plan
/// successfully.
///
/// The ordering is the failure policy. Nothing is written to any peer until the primary is
/// proven good, so a broken build cannot reach the fleet - there is no separate guard that
/// could be forgotten. The caller enforces this by simply not calling in.
///
/// Handoff is staged then moved: files land in a staging folder the peer's agent does not
/// look at, and only a completed folder is moved into incoming. A move within one share is
/// atomic on NTFS, so a poller can never observe a half-copied run.
///
/// This does NOT wait out the soak window. The soak deadline travels in the manifest as
/// notBeforeUtc and is the peer's business, so a CI runner is never held for an hour.
/// </summary>
public static class Propagator
{
    /// <summary>
    /// Where the shipped tool lands inside a run folder. The peer agent's poller looks for
    /// exactly this, so it must not vary with how the primary happened to be launched.
    /// </summary>
    public const string ToolFolderName = "tool";

    /// <summary>
    /// The frozen contract between a run folder and the peer's poll script: whatever this
    /// build needed in order to start, it is behind this filename.
    /// </summary>
    public const string LauncherCmd = "apply.cmd";

    /// <summary>The same launcher for a Unix peer. Both are always written - see ShipTool.</summary>
    public const string LauncherSh = "apply.sh";

    /// <summary>Written into a held run's folder: releases it from the server itself.</summary>
    public const string ReleaseCmd = "release.cmd";

    /// <summary>The same for a Unix server.</summary>
    public const string ReleaseSh = "release.sh";

    /// <summary>
    /// Sibling of the peer's incoming folder. Must share its volume for the atomic move, which
    /// is exactly the layout `install-agent` creates - hence the shared constant.
    /// </summary>
    private const string StagingFolderName = AgentLayout.StagingFolderName;

    /// <summary>
    /// Ships every peer plan. <paramref name="primarySucceededAt"/> starts the soak clock -
    /// pass the moment the primary finished applying, not the moment the plan was built.
    /// </summary>
    public static List<PropagationResult> Propagate(
        RolloutPlan plan,
        string stagingRoot,
        int keepRuns,
        DateTimeOffset primarySucceededAt,
        bool hold = false,
        bool compress = false)
    {
        var results      = new List<PropagationResult>();
        var notBeforeUtc = primarySucceededAt.ToUniversalTime().AddSeconds(plan.WaitSeconds);

        // SelectedPeers, not Peers: a box an srv: directive excluded is not "nothing to ship",
        // it is "not part of this run" - it gets no run folder and no report entry.
        foreach (var peer in plan.SelectedPeers)
        {
            var result = new PropagationResult
            {
                ServerName    = peer.ServerName,
                IncomingShare = string.Join(" | ", peer.IncomingShares),
                StepCount     = peer.Steps.Count,
                NotBeforeUtc  = notBeforeUtc
            };

            // Every step in this run was Global scope, so there is nothing for this box to
            // apply. Shipping an empty run folder would still be picked up by its poller,
            // logged, and marked complete - noise standing in for work that does not exist.
            if (peer.Steps.Count == 0)
            {
                result.Success     = true;
                result.CompletedAt = DateTimeOffset.Now;
                results.Add(result);
                Console.WriteLine($"\n  → {peer.ServerName}: nothing server-scoped in this run - not shipped.");
                continue;
            }

            Console.WriteLine(hold
                ? $"\n  → {peer.ServerName}: {peer.Steps.Count} step(s), held until released"
                : $"\n  → {peer.ServerName}: {peer.Steps.Count} step(s), " +
                  $"applies no earlier than {notBeforeUtc.ToLocalTime():HH:mm:ss}");

            try
            {
                Ship(plan, peer, stagingRoot, keepRuns, notBeforeUtc, result, hold, compress);
                result.Success = true;
                Console.WriteLine(hold
                    ? $"    ✓ Held in {result.RunFolder}"
                    : $"    ✓ Delivered to {result.RunFolder}");
            }
            catch (Exception ex)
            {
                result.Success      = false;
                result.ErrorMessage = ex.Message;
                Console.WriteLine($"    ✗ {ex.Message}");
            }

            result.CompletedAt = DateTimeOffset.Now;
            results.Add(result);
        }

        return results;
    }

    // -- One peer --------------------------------------------------------------

    /// <summary>
    /// Delivers one server's run folder. Public because the local agent fallback ships to
    /// this same box through it: a ServerPlan whose incomingShare is a local path is just a
    /// peer that happens to be nearby, and there is deliberately no second delivery code path.
    /// </summary>
    public static void Ship(
        RolloutPlan plan,
        ServerPlan peer,
        string stagingRoot,
        int keepRuns,
        DateTimeOffset notBeforeUtc,
        PropagationResult result,
        bool hold = false,
        bool compress = false)
    {
        using var folders = OpenDeployFolders(
            peer.ServerName, peer.Hostname, peer.IncomingShares, peer.ShareUsername, peer.SharePassword);

        result.IncomingShare = folders.Address;

        if (folders.Share is not null)
        {
            result.ConnectedAs = folders.Share.Username;
            Console.WriteLine($"    Connected to {folders.Share.Root} as {folders.Share.Username}");
        }

        var incoming    = folders.Incoming;
        var peerStaging = Path.Combine(folders.Staging, plan.RunId);
        var peerRun     = Path.Combine(incoming, plan.RunId);

        if (Directory.Exists(peerRun))
            throw new DeployException(
                $"Server '{peer.ServerName}': run folder '{peerRun}' already exists. " +
                "Refusing to overwrite a run the peer may be mid-way through.");

        // A staging folder left behind by an earlier failed attempt would otherwise merge
        // its stale artifacts into this run.
        FileHelper.TryDeleteDirectory(peerStaging);
        Directory.CreateDirectory(peerStaging);

        try
        {
            CopyArtifacts(peer, stagingRoot, peerStaging, compress);
            result.ToolShipped = ShipTool(peerStaging);
            WriteManifest(plan, peer, peerStaging, notBeforeUtc);

            // Held: the agent never reads staging, so the complete run waits there for
            // `release`, which re-stamps notBeforeUtc and makes this same move.
            if (hold)
            {
                WriteReleaseScripts(peerStaging);
                result.RunFolder = peerStaging;
                return;
            }

            // The atomic handoff. Until this line the peer sees nothing it would act on.
            Directory.Move(peerStaging, peerRun);
            result.RunFolder = peerRun;
        }
        catch
        {
            // Never leave a partial staging folder on a share: the next run would find it and
            // refuse, or worse, merge into it.
            FileHelper.TryDeleteDirectory(peerStaging);
            throw;
        }

        Prune(incoming, keepRuns);
    }

    // -- Share -----------------------------------------------------------------

    /// <summary>How long an address gets to answer on tcp/445 before the next one is tried.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Opens one server's deploy share through the first of its incomingShare addresses that
    /// works, and resolves its incoming and staging folders to paths this process can use - the
    /// UNC paths themselves on Windows, paths into the mount on macOS. Dispose to close the
    /// session or unmount. Shared with `ship` and `release`, which reach the same two folders.
    ///
    /// With several addresses, each is first probed on tcp/445 (a share session or mount against
    /// a dead address can hang for tens of seconds), and the box behind it is checked against its
    /// host marker - a private address can belong to another machine on the sender's network.
    /// One address carries the whole delivery: staging and incoming must be reached the same way
    /// for the final move to stay a rename. A single address behaves exactly as it always has.
    /// </summary>
    internal static DeployFolders OpenDeployFolders(
        string serverName, string? hostname, IReadOnlyList<string> incomingShares, string? username, string? password)
    {
        if (incomingShares.Count == 0)
            throw new DeployException(
                $"Server '{serverName}' has no incomingShare configured. " +
                "Set it to the UNC path of that box's incoming folder, e.g. \"\\\\\\\\WEB02\\\\deploy\\\\incoming\".");

        var several  = incomingShares.Count > 1;
        var failures = new List<string>();

        foreach (var address in incomingShares)
        {
            // Expanded here, on the sender, because this path names a location the sender must
            // reach - unlike a step's destination path, which belongs to the box that applies it.
            var configured = FileHelper.ExpandEnvVars(address).TrimEnd('\\', '/');

            if (several && !NetworkShare.IsReachable(configured, ProbeTimeout))
            {
                failures.Add($"{address}: no answer");
                Console.WriteLine($"    · {address}: no answer - trying the next address");
                continue;
            }

            NetworkShare? share = null;
            try
            {
                // Authenticate before touching anything. In a workgroup the primary has no identity
                // the peer recognises, so without this every path below fails with access denied. A
                // null means no credentials were configured, the domain / mirrored-account case.
                share = NetworkShare.Connect(configured, username, password);

                var incoming   = share?.LocalPath(configured) ?? configured;
                var deployRoot = Path.GetDirectoryName(incoming);

                // Staging has to sit beside incoming on the same share, or the move stops being a
                // rename and becomes a copy - losing the atomicity the whole handoff rests on.
                if (string.IsNullOrWhiteSpace(deployRoot) || (share is not null && !share.Contains(deployRoot)))
                    throw new DeployException(
                        $"incomingShare '{configured}' has no parent directory, so there is nowhere to stage " +
                        "beside it. Point it at a subfolder of the share (\"\\\\\\\\WEB02\\\\deploy\\\\incoming\"), " +
                        "not the share root.");

                var (verdict, names) = HostMarker.Check(deployRoot, hostname, serverName);

                if (verdict == HostMarker.Verdict.Mismatch)
                    throw new DeployException(
                        $"this address reaches {string.Join(" / ", names)}, not {hostname ?? serverName}.");

                if (verdict == HostMarker.Verdict.Missing && several)
                    Console.WriteLine(
                        $"    ! {address}: no {HostMarker.FileName} there, so this cannot be confirmed to be " +
                        $"{hostname ?? serverName}. Re-run `dytools-deploy install-agent` on that box to write one.");

                if (several) Console.WriteLine($"    Using {address}");

                return new DeployFolders(share, address, incoming, Path.Combine(deployRoot, StagingFolderName));
            }
            catch (Exception ex)
            {
                share?.Dispose();
                if (!several) throw new DeployException($"Server '{serverName}': {ex.Message}");

                failures.Add($"{address}: {ex.Message}");
                Console.WriteLine($"    · {address}: {ex.Message} - trying the next address");
            }
        }

        throw new DeployException(
            $"Server '{serverName}': none of its incomingShare addresses could be used.\n      " +
            string.Join("\n      ", failures));
    }

    internal sealed record DeployFolders(NetworkShare? Share, string Address, string Incoming, string Staging) : IDisposable
    {
        public void Dispose() => Share?.Dispose();
    }

    // -- Payload ---------------------------------------------------------------

    /// <summary>
    /// Copies only the artifacts this peer's steps actually reference. A peer never receives
    /// Global-scope output (a Velopack upload), so its folder holds only what it will apply.
    /// </summary>
    private static void CopyArtifacts(ServerPlan peer, string stagingRoot, string peerStaging, bool compress)
    {
        var artifacts = peer.Steps
            .Select(s => s.Artifact)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var relative in artifacts)
        {
            var normalized = relative.Replace('/', Path.DirectorySeparatorChar);
            var source     = Path.Combine(stagingRoot, normalized);

            if (!Directory.Exists(source))
                throw new DeployException(
                    $"Artifact '{relative}' is missing from the run's staging folder ({source}). " +
                    "Propagation must run before the artifacts are cleaned up.");

            if (!compress)
            {
                CopyProgress.Copy(CopyProgress.Pairs(source, Path.Combine(peerStaging, normalized)), relative);
                continue;
            }

            // One file instead of thousands: over SMB the per-file round trips, not the bytes,
            // are what make a publish folder slow to copy. The agent expands it before applying.
            var zip = source + ArtifactZip.Extension;
            if (!File.Exists(zip)) ArtifactZip.Create(source, zip);
            CopyProgress.Copy([(zip, Path.Combine(peerStaging, normalized) + ArtifactZip.Extension)], relative + ArtifactZip.Extension);
        }
    }

    /// <summary>
    /// Ships this tool itself, so a peer applies the exact build that planned the run and
    /// version skew between primary and peer is impossible by construction.
    ///
    /// The whole payload directory travels, not one file. A .NET tool is framework-dependent:
    /// the executable is an apphost that is useless without its managed dll, deps.json and
    /// runtimeconfig.json beside it - and when the tool is installed with `dotnet tool install`
    /// there is no apphost in the package at all, only the dll. Copying a single binary
    /// produced a run folder the peer could not execute.
    ///
    /// Alongside it goes a launcher, generated here because this is the only place that knows
    /// how this particular build starts. Both a .cmd and a .sh are written: the primary is
    /// often a Linux runner shipping to a Windows peer, so it cannot pick one.
    ///
    /// Returns false rather than throwing when there is nothing shippable. The artifacts are
    /// still worth delivering - a peer with a stale tool can apply them - and the caller
    /// records the gap in the report.
    /// </summary>
    private static bool ShipTool(string peerStaging)
    {
        var toolDir = Path.Combine(peerStaging, ToolFolderName);

        // Single-file publish: there is no managed Location to read, and the executable
        // genuinely is the whole thing. Ship it alone and launch it directly.
        var entryAssembly = Assembly.GetEntryAssembly();
        var managedPath   = entryAssembly?.Location;

        if (string.IsNullOrEmpty(managedPath) || !File.Exists(managedPath))
            return ShipSingleFile(toolDir);

        var payloadDir = Path.GetDirectoryName(managedPath);

        if (string.IsNullOrEmpty(payloadDir) || !Directory.Exists(payloadDir))
        {
            Console.WriteLine("    ! Cannot locate this tool's payload directory - shipping artifacts only.");
            return false;
        }

        Directory.CreateDirectory(toolDir);

        // The XML doc file is the single largest thing in the payload and means nothing on
        // a peer. Everything else travels, pdbs included - a stack trace from a failed
        // apply is worth more than the bytes.
        var payload = Directory.GetFiles(payloadDir)
            .Where(file => !Path.GetExtension(file).Equals(".xml", StringComparison.OrdinalIgnoreCase))
            .Select(file => (file, Path.Combine(toolDir, Path.GetFileName(file))))
            .ToList();
        CopyProgress.Copy(payload, ToolFolderName);

        WriteLaunchers(toolDir, Path.GetFileName(managedPath), selfContained: false);
        return true;
    }

    private static bool ShipSingleFile(string toolDir)
    {
        var processPath = Environment.ProcessPath;

        // Launched as `dotnet <dll>` with no managed location to read: nothing here is
        // shippable, since copying the shared host would put a launcher on the peer with
        // nothing to launch.
        if (string.IsNullOrEmpty(processPath) || !File.Exists(processPath) ||
            Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("    ! No shippable binary for this build - shipping artifacts only.");
            return false;
        }

        Directory.CreateDirectory(toolDir);
        var name = Path.GetFileName(processPath);
        CopyProgress.Copy([(processPath, Path.Combine(toolDir, name))], ToolFolderName);

        WriteLaunchers(toolDir, name, selfContained: true);
        return true;
    }

    /// <summary>
    /// Writes the one file the peer's frozen poll script looks for. Everything version- and
    /// layout-specific is decided here, at propagation time, which is what lets poll.cmd stay
    /// unchanged on every box in the fleet for the life of the tool.
    /// </summary>
    private static void WriteLaunchers(string toolDir, string entryFile, bool selfContained)
    {
        var cmd = selfContained
            ? $"""
               @echo off
               REM Generated by the primary at propagation time. Do not edit.
               "%~dp0{entryFile}" %*

               """
            : $"""
               @echo off
               REM Generated by the primary at propagation time. Do not edit.
               REM Framework-dependent build: launched through the shared host.
               setlocal
               set "DOTNET=dotnet"
               REM Task Scheduler runs as SYSTEM, whose PATH is not always refreshed after a
               REM runtime install. Fall back to the default install location before giving up.
               where dotnet >nul 2>&1 || set "DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
               "%DOTNET%" "%~dp0{entryFile}" %*

               """;

        var sh = selfContained
            ? $"""
               #!/bin/sh
               # Generated by the primary at propagation time. Do not edit.
               DIR=$(cd "$(dirname "$0")" && pwd)
               exec "$DIR/{entryFile}" "$@"

               """
            : $"""
               #!/bin/sh
               # Generated by the primary at propagation time. Do not edit.
               DIR=$(cd "$(dirname "$0")" && pwd)
               exec dotnet "$DIR/{entryFile}" "$@"

               """;

        File.WriteAllText(Path.Combine(toolDir, LauncherCmd), cmd);

        var shPath = Path.Combine(toolDir, LauncherSh);
        File.WriteAllText(shPath, sh);

        // A share written from Windows carries no mode bits, so a Unix peer would find the
        // launcher non-executable. Set it when we can; the peer's poll script does not depend
        // on the bit (it invokes /bin/sh explicitly) so failing here is not fatal.
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(shPath,
                    UnixFileMode.UserRead  | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            catch { /* mode bits are a convenience here, not the contract */ }
        }
    }

    /// <summary>
    /// Lets someone on the server release a held run without a config or a share: run
    /// release.cmd in the run's folder. The scripts copy the run's own tool out first and run it
    /// from there, because the release moves this very folder and Windows will not move a folder
    /// holding a running program. They are removed again by the release itself.
    /// </summary>
    internal static void WriteReleaseScripts(string runFolder)
    {
        // One parenthesised block from the copy on: cmd reads a batch file line by line, and
        // after the move this file is gone - a block is read whole before it runs.
        var cmd = $$"""
            @echo off
            REM Releases this held run on this server. Generated by `dytools-deploy ship --hold`.
            REM   {{ReleaseCmd}}            apply it at the agent's next poll
            REM   {{ReleaseCmd}} 10         apply it in 10 minutes
            REM   {{ReleaseCmd}} discard    delete it without applying
            setlocal EnableDelayedExpansion
            set "ARGS="
            set "SECS="
            if /i "%~1"=="discard" set "ARGS=--discard"
            if not defined ARGS if not "%~1"=="" set /a SECS=%~1*60
            if defined SECS set "ARGS=--wait !SECS!"
            set "PAUSE="
            echo %cmdcmdline% | find /i "%~nx0" >nul && set "PAUSE=1"
            set "RUN=%~dp0"
            set "RUN=!RUN:~0,-1!"
            set "TOOLCOPY=%TEMP%\dytools-release-%RANDOM%%RANDOM%"
            (
              xcopy "!RUN!\{{ToolFolderName}}" "!TOOLCOPY!" /e /i /q /y >nul
              cd /d "!TOOLCOPY!"
              call "!TOOLCOPY!\{{LauncherCmd}}" release --run "!RUN!" !ARGS!
              set "CODE=!errorlevel!"
              cd /d "%TEMP%"
              rd /s /q "!TOOLCOPY!" >nul 2>&1
              if defined PAUSE pause
              exit /b !CODE!
            )

            """;

        var sh = $$"""
            #!/bin/sh
            # Releases this held run on this server. Generated by `dytools-deploy ship --hold`.
            #   sh {{ReleaseSh}}            apply it at the agent's next poll
            #   sh {{ReleaseSh}} 10         apply it in 10 minutes
            #   sh {{ReleaseSh}} discard    delete it without applying
            set -eu
            RUN=$(cd "$(dirname "$0")" && pwd)
            case "${1:-}" in
              "")      ARGS="" ;;
              discard) ARGS="--discard" ;;
              *)       ARGS="--wait $(( $1 * 60 ))" ;;
            esac
            TOOLCOPY=$(mktemp -d)
            cp -R "$RUN/{{ToolFolderName}}/." "$TOOLCOPY/"
            cd "$TOOLCOPY"
            code=0
            sh "$TOOLCOPY/{{LauncherSh}}" release --run "$RUN" $ARGS || code=$?
            cd /
            rm -rf "$TOOLCOPY"
            exit $code

            """;

        File.WriteAllText(Path.Combine(runFolder, ReleaseCmd), cmd.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"));
        File.WriteAllText(Path.Combine(runFolder, ReleaseSh), sh);
    }

    private static void WriteManifest(
        RolloutPlan plan, ServerPlan peer, string peerStaging, DateTimeOffset notBeforeUtc)
    {
        var manifest = new DeployManifest
        {
            RunId        = plan.RunId,
            CommitSha    = plan.CommitSha,
            Primary      = plan.Self.ServerName,
            Server       = peer.ServerName,
            CreatedUtc   = DateTimeOffset.UtcNow,
            NotBeforeUtc = notBeforeUtc,
            Steps        = peer.Steps
        };

        File.WriteAllText(
            Path.Combine(peerStaging, DeployManifest.FileName),
            JsonSerializer.Serialize(manifest, JsonOptions.Write));
    }

    // -- Retention -------------------------------------------------------------

    /// <summary>
    /// Keeps the newest <paramref name="keepRuns"/> run folders and deletes the rest, so a
    /// peer's share does not grow without bound.
    ///
    /// Ordered by folder name, not timestamp: a run id leads with yyyyMMdd-HHmmss, so its
    /// name sorts chronologically and stays correct regardless of what copy times the share
    /// recorded or how the clocks on the two boxes compare.
    ///
    /// Best-effort - a share that will not let us tidy up is not a reason to fail a delivery
    /// that already landed.
    /// </summary>
    internal static void Prune(string incoming, int keepRuns)
    {
        if (keepRuns <= 0) return;

        try
        {
            var stale = Directory.GetDirectories(incoming)
                .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Skip(keepRuns)
                .ToList();

            foreach (var dir in stale)
            {
                FileHelper.TryDeleteDirectory(dir);
                Console.WriteLine($"    Pruned old run {Path.GetFileName(dir)}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    ! Could not prune old runs: {ex.Message}");
        }
    }
}
