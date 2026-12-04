using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Dytools.DeployTool.Helpers;

/// <summary>
/// Authenticates the primary to a peer's share for the length of one handoff.
///
/// Needed because a workgroup has no shared identity. A self-hosted Actions runner installs as
/// a service running as NETWORK SERVICE, which authenticates over the network as the machine
/// account (WEB01$) - a name the peer has never heard of and, with no domain controller, never
/// will. Every copy fails with access denied no matter what the share grants.
///
/// The alternative is mirrored local accounts (same username and password on both boxes, runner
/// service reconfigured to log on as it). This class exists so that is a choice rather than a
/// requirement: point the config at a credential and the tool establishes the session itself.
///
/// Scoped to a `using`. The connection is deviceless - no drive letter - so nothing is left
/// mapped, and concurrent runs on different peers do not fight over letters.
///
/// The password is never logged, never written to a report, and never reaches a manifest.
/// </summary>
public sealed class NetworkShare : IDisposable
{
    private const int ResourceTypeDisk = 0x00000001;

    private const int ErrorAccessDenied              = 5;
    private const int ErrorBadNetPath                = 53;
    private const int ErrorBadNetName                = 67;
    private const int ErrorInvalidPassword           = 86;
    private const int ErrorNoNetOrBadPath            = 1203;
    private const int ErrorSessionCredentialConflict = 1219;
    private const int ErrorLogonFailure              = 1326;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;
        public string? LocalName;
        public string RemoteName;
        public string? Comment;
        public string? Provider;
    }

    // Both return a Win32 error code directly rather than through GetLastError.
    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(
        ref NetResource netResource, string? password, string? username, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(string name, int flags, bool force);

    private NetworkShare(string root, string username, string? mountPoint = null, bool ownsMount = false)
    {
        Root        = root;
        Username    = username;
        _mountPoint = mountPoint;
        _ownsMount  = ownsMount;
    }

    /// <summary>macOS only: where the share is mounted. Null on Windows, where UNC paths work as they are.</summary>
    private readonly string? _mountPoint;

    /// <summary>macOS only: whether this instance mounted the share (and so unmounts it), or reused a mount.</summary>
    private readonly bool _ownsMount;

    /// <summary>The share the session was opened against, e.g. <c>\\WEB02\deploy</c>.</summary>
    public string Root { get; }

    /// <summary>
    /// A path inside this share, as this process must open it: unchanged on Windows, rewritten
    /// into the mount point on macOS (<c>\\WEB02\deploy\incoming</c> → <c>/tmp/…/incoming</c>).
    /// </summary>
    public string LocalPath(string uncPath)
        => _mountPoint is null ? uncPath : MapIntoMount(Root, _mountPoint, uncPath);

    /// <summary>The mount-point form of a UNC path inside the share rooted at <paramref name="root"/>.</summary>
    public static string MapIntoMount(string root, string mountPoint, string uncPath)
    {
        var normalized = uncPath.Replace('/', '\\').TrimEnd('\\');

        // Whole segments only: \\WEB02\deploy must not claim \\WEB02\deploy2.
        if (!normalized.Equals(root, StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"'{uncPath}' is not inside {root}.", nameof(uncPath));

        var rest = normalized[root.Length..].Trim('\\');
        return rest.Length == 0
            ? mountPoint
            : Path.Combine(mountPoint, rest.Replace('\\', Path.DirectorySeparatorChar));
    }

    /// <summary>Whether a path returned by <see cref="LocalPath"/> (or a parent of one) is still inside the share.</summary>
    public bool Contains(string localPath)
    {
        var root = _mountPoint ?? Root;
        var path = localPath.TrimEnd('\\', '/');
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && path.Length >= root.TrimEnd('\\', '/').Length;
    }

    /// <summary>Who we authenticated as. Safe to log - this is the username, never the password.</summary>
    public string Username { get; }

    /// <summary>
    /// Opens an authenticated session to the share containing <paramref name="uncPath"/>, or
    /// returns null when none is needed or possible - no username configured, a local path, or
    /// a non-Windows primary. A null return means "carry on with the identity you already have",
    /// which is the single-identity case the tool has always supported.
    ///
    /// Takes the raw config values, not expanded ones, so it can tell a %VAR% reference from a
    /// password someone pasted into a file they are about to commit.
    /// </summary>
    public static NetworkShare? Connect(string uncPath, string? rawUsername, string? rawPassword)
    {
        var root = ShareRootOf(uncPath);

        if (root is null)
        {
            if (!string.IsNullOrWhiteSpace(rawUsername))
                Console.WriteLine(
                    $"    ! '{uncPath}' is not a UNC share path, so the configured username is " +
                    "ignored. Credentials only apply to \\\\server\\share paths.");
            return null;
        }

        // macOS cannot open a UNC path at all, so a share is always mounted - with or without
        // a configured account.
        if (OperatingSystem.IsMacOS())
            return MountOnMac(root, rawUsername, rawPassword);

        if (string.IsNullOrWhiteSpace(rawUsername)) return null;

        if (!OperatingSystem.IsWindows())
        {
            // The Win32 connection API has no counterpart here. A Linux primary reaches a peer
            // through a CIFS mount, and the mount already carries the credentials.
            Console.WriteLine(
                "    ! Share credentials are a Windows facility - ignored on this platform. " +
                "Mount the share with its credentials before running the deploy.");
            return null;
        }

        var username = Qualify(rawUsername.Trim(), root);
        var password = ResolvePassword(rawPassword);

        var resource = new NetResource { Type = ResourceTypeDisk, RemoteName = root };
        var code     = WNetAddConnection2(ref resource, password, username, 0);

        // Windows permits one credential set per server per logon session. An existing session -
        // opened by the runner, by Explorer, or by an earlier peer in this same run - collides
        // with ours. Drop it and retry; we are the ones who need it now.
        if (code == ErrorSessionCredentialConflict)
        {
            WNetCancelConnection2(root, 0, true);
            code = WNetAddConnection2(ref resource, password, username, 0);
        }

        if (code != 0)
            throw new DeployException(Explain(code, root, username));

        return new NetworkShare(root, username);
    }

    public void Dispose()
    {
        if (_mountPoint is not null)
        {
            if (!_ownsMount) return;

            // Best effort: a share left mounted under the temp folder is untidy, not harmful.
            try
            {
                RunAttached("umount", $"\"{_mountPoint}\"");
                Directory.Delete(_mountPoint);
            }
            catch { /* nothing left to do about it */ }
            return;
        }

        // Best effort, and not forced: an open handle here means something is still reading the
        // share, and tearing that out would be worse than leaving a session behind for the
        // few seconds until the process exits.
        try { WNetCancelConnection2(Root, 0, false); } catch { /* nothing left to do about it */ }
    }

    // -- Reachability ----------------------------------------------------------

    /// <summary>
    /// Whether an incomingShare address answers: tcp/445 on its host for a UNC path, the folder
    /// existing for a local one. Cheap and bounded, unlike a share session or mount against a dead
    /// address, so it is what decides whether the next address is worth trying.
    /// </summary>
    public static bool IsReachable(string path, TimeSpan timeout)
    {
        var root = ShareRootOf(path);
        if (root is null) return Directory.Exists(path);

        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            return client.ConnectAsync(root[2..].Split('\\')[0], 445).Wait(timeout) && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    // -- macOS -----------------------------------------------------------------

    /// <summary>
    /// Mounts the share with mount_smbfs, or reuses a mount already open for it (one made in
    /// Finder, say - macOS refuses a second mount of the same share by the same user).
    ///
    /// The password is never passed: putting it in the smb:// URL would show it in the process
    /// list. mount_smbfs takes it from the login Keychain (Finder → Go → Connect to Server, tick
    /// "Remember this password in my keychain") or asks for it in this terminal.
    /// </summary>
    private static NetworkShare MountOnMac(string root, string? rawUsername, string? rawPassword)
    {
        var parts = root[2..].Split('\\');
        var (host, shareName) = (parts[0], parts[1]);
        var username = string.IsNullOrWhiteSpace(rawUsername) ? null : Qualify(rawUsername.Trim(), root);

        var existing = FindSmbMount(ReadMountTable(), host, shareName);
        if (existing is not null)
            return new NetworkShare(root, existing.Value.User ?? username ?? "(existing mount)", existing.Value.MountPoint);

        if (!string.IsNullOrEmpty(rawPassword))
            Console.WriteLine(
                "    The configured password is not used on macOS: mount_smbfs takes it from your Keychain, " +
                "or asks for it below.");

        var mountPoint = Path.Combine(Path.GetTempPath(), $"dytools-smb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(mountPoint);

        var url = $"//{(username is null ? string.Empty : SmbUser(username) + "@")}{host}/{Uri.EscapeDataString(shareName)}";
        var exitCode = RunAttached("mount_smbfs", $"\"{url}\" \"{mountPoint}\"");

        if (exitCode != 0)
        {
            try { Directory.Delete(mountPoint); } catch { /* empty temp folder */ }
            throw new DeployException(
                $"Could not mount {root} (mount_smbfs exit {exitCode}). Check the host is reachable on " +
                "tcp/445 and the account is right. To stop being asked for the password, connect once in " +
                $"Finder (Go → Connect to Server → smb://{host}/{shareName}) and tick \"Remember this password " +
                "in my keychain\".");
        }

        return new NetworkShare(root, username ?? "(this Mac's user)", mountPoint, ownsMount: true);
    }

    /// <summary>"PEER\\user" → "PEER;user", percent-encoded: mount_smbfs's URL form for a domain or machine account.</summary>
    public static string SmbUser(string username)
    {
        var parts = username.Split('\\', 2);
        return parts.Length == 2
            ? Uri.EscapeDataString(parts[0]) + ";" + Uri.EscapeDataString(parts[1])
            : Uri.EscapeDataString(username);
    }

    /// <summary>
    /// The mount point of an smbfs mount of <paramref name="share"/> on <paramref name="host"/>, read
    /// from `mount` output such as "//deploysvc@10.0.0.5/deploy on /Volumes/deploy (smbfs, …)".
    /// </summary>
    public static (string MountPoint, string? User)? FindSmbMount(string mountOutput, string host, string share)
    {
        foreach (var line in mountOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(line.Trim(),
                @"^//(?:(?<user>[^@]+)@)?(?<host>[^/\s]+)/(?<share>\S+) on (?<path>.+) \(smbfs");
            if (!match.Success) continue;

            var lineShare = Uri.UnescapeDataString(match.Groups["share"].Value);
            if (!match.Groups["host"].Value.Equals(host, StringComparison.OrdinalIgnoreCase) ||
                !lineShare.Equals(share, StringComparison.OrdinalIgnoreCase))
                continue;

            var user = match.Groups["user"].Success
                ? Uri.UnescapeDataString(match.Groups["user"].Value).Replace(';', '\\')
                : null;
            return (match.Groups["path"].Value, user);
        }

        return null;
    }

    private static string ReadMountTable()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("mount")
                { RedirectStandardOutput = true, UseShellExecute = false });
            if (process is null) return string.Empty;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return output;
        }
        catch { return string.Empty; }
    }

    /// <summary>Runs attached to this terminal, so mount_smbfs can ask for a password.</summary>
    private static int RunAttached(string fileName, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(fileName, arguments) { UseShellExecute = false })
            ?? throw new DeployException($"Could not start {fileName}.");
        process.WaitForExit();
        return process.ExitCode;
    }

    // -- Helpers ---------------------------------------------------------------

    /// <summary>
    /// <c>\\WEB02\deploy\incoming</c> → <c>\\WEB02\deploy</c>. The connection API authenticates
    /// against a share, not a folder inside one; passing the deeper path fails.
    /// </summary>
    public static string? ShareRootOf(string uncPath)
    {
        var path = (uncPath ?? string.Empty).Replace('/', '\\').TrimEnd('\\');

        if (!path.StartsWith(@"\\", StringComparison.Ordinal)) return null;

        var parts = path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 2 ? null : $@"\\{parts[0]}\{parts[1]}";
    }

    /// <summary>
    /// Qualifies a bare username with the peer's name, so "deploysvc" reaches the peer's local
    /// account rather than being offered with the primary's own workgroup as its domain.
    ///
    /// Not done when the share is addressed by IP: "10.0.1.20\deploysvc" is not a domain Windows
    /// will accept, and a bare name is what works there. An already-qualified name
    /// (<c>PEER\user</c>, <c>user@domain</c>) is left exactly as written.
    /// </summary>
    public static string Qualify(string username, string shareRoot)
    {
        if (username.Contains('\\') || username.Contains('@')) return username;

        var host = shareRoot[2..].Split('\\')[0];
        return IPAddress.TryParse(host, out _) ? username : $@"{host}\{username}";
    }

    /// <summary>
    /// Expands the configured password. Public because it is the validation seam: the checks
    /// below are platform-independent, while <see cref="Connect"/> declines on a non-Windows
    /// primary before it ever gets here.
    ///
    /// Refuses the two ways this quietly goes wrong: a
    /// literal secret sitting in a file headed for git, and an environment reference whose
    /// variable was never set - which would otherwise be offered to the peer verbatim and come
    /// back as an unexplained logon failure.
    /// </summary>
    public static string ResolvePassword(string? rawPassword)
    {
        if (string.IsNullOrEmpty(rawPassword)) return string.Empty;

        var isReference = LooksLikeEnvReference(rawPassword);

        if (!isReference)
            Console.WriteLine(
                "    ! The peer password is written literally in deploy-config.json. Use " +
                "\"%DEPLOY_SHARE_PASSWORD%\" and set it from a secret instead - this file is " +
                "in your repository.");

        var expanded = FileHelper.ExpandEnvVars(rawPassword);

        // Two ways an environment reference fails to produce a password, and they look nothing
        // alike from here. An ABSENT variable survives expansion unchanged, so "%FOO%" comes back
        // as "%FOO%". A variable that is present but EMPTY expands cleanly to "" - which is what
        // GitHub Actions produces when `${ secrets.X }` names a secret that does not exist, or
        // an environment secret a job without an `environment:` key cannot see. That second case
        // is the dangerous one: it looks like success and authenticates with a blank password.
        if (isReference && (LooksLikeEnvReference(expanded) || expanded.Length == 0))
            throw new DeployException(
                $"The peer password references {rawPassword}, which resolved to nothing. " +
                "On a GitHub runner this almost always means the secret does not exist, or it is " +
                "an ENVIRONMENT secret - those are invisible to a job that does not declare " +
                "`environment:`, and expand to an empty string rather than failing. Create it " +
                "under Settings -> Secrets and variables -> Actions -> Repository secrets, and " +
                "check the job log shows a value (masked as ***) rather than a blank.");

        return expanded;
    }

    /// <summary>Server name out of a share root, for diagnostics that name a host to test.</summary>
    private static string HostOf(string shareRoot) => shareRoot[2..].Split('\\')[0];

    private static bool LooksLikeEnvReference(string value)
        => Regex.IsMatch(value, @"%[A-Z_][A-Z0-9_]*%|\$\{?[A-Z_][A-Z0-9_]*\}?",
               RegexOptions.IgnoreCase);

    /// <summary>
    /// Turns a Win32 code into the thing to go and change. These failures land in a CI log that
    /// nobody is watching live, so "error 1326" is worth spelling out once here.
    /// </summary>
    private static string Explain(int code, string root, string username) => code switch
    {
        ErrorLogonFailure or ErrorInvalidPassword =>
            $"Could not authenticate to {root} as '{username}': the username or password was " +
            "rejected. For a workgroup peer this must be a local account ON THAT BOX - write it " +
            "as PEERNAME\\user, or bare when the share is addressed by IP.",

        ErrorAccessDenied =>
            $"Authenticated to {root} as '{username}', but that account is not allowed to write " +
            "there. Grant it Change on the share and Modify on the folder - on the share root, " +
            "not just incoming: the handoff stages beside incoming and moves across.",

        ErrorBadNetPath or ErrorNoNetOrBadPath =>
            $"Cannot reach {root}. Check the peer is up, that TCP 445 is open to it (on EC2 that " +
            "is a security-group rule), and that the name resolves - a Windows computer name " +
            "will not resolve across VPC subnets, so use the private IP.",

        // 67 and 53 overlap in practice: Windows reports "bad net name" both for a share that
        // is missing and for a host it could not resolve at all. Saying only the former sends
        // people to re-create a share that already exists.
        ErrorBadNetName =>
            $"Could not reach {root}. Either the share does not exist on that host, or the host " +
            "name did not resolve from here. Check, in this order, from THIS box:\n" +
            $"      Resolve-DnsName {HostOf(root)}          - a Windows computer name only resolves\n" +
            "                                        by broadcast within one subnet; across VPC\n" +
            "                                        subnets use the private IP in incomingShare\n" +
            $"      Test-NetConnection {HostOf(root)} -Port 445\n" +
            $"      net view \\\\{HostOf(root)}                - lists its shares\n" +
            "    If the share really is missing, create it on that host with: " +
            @"net share deploy=C:\deploy /grant:deploysvc,CHANGE",

        ErrorSessionCredentialConflict =>
            $"Another session to that server is already open with different credentials, and " +
            $"dropping it did not help. Run `net use` on the primary to see it, `net use " +
            $"{root} /delete` to clear it.",

        _ => $"Could not connect to {root} as '{username}': {new Win32Exception(code).Message} " +
             $"(win32 {code})."
    };
}
