using System.Text.Json;
using Dytools.DeployTool;
using Dytools.DeployTool.Helpers;
using Dytools.DeployTool.Models.Config;
using Dytools.DeployTool.Models.Manifest;
using Dytools.DeployTool.Resolvers;
using Dytools.DeployTool.Services;

namespace Dytools.DeployToolUnitTest;

/// <summary>
/// Covers `ship` (hand delivery of a prebuilt folder), `--hold`, and `release`.
///
/// As with PropagatorTests, a server's share is a local folder: delivery only ever needs a
/// reachable path, so the whole hand path runs without SMB.
/// </summary>
[TestClass]
public sealed class ShipTests
{
    private string _root = string.Empty;
    private string _stagingRoot = string.Empty;
    private string _deployRoot = string.Empty;
    private string _incoming = string.Empty;
    private string _staging = string.Empty;

    private const string RunId = "20261204-101500-manual";

    [TestInitialize]
    public void Setup()
    {
        _root        = Path.Combine(Path.GetTempPath(), "DeployToolTests", Guid.NewGuid().ToString("N"));
        _stagingRoot = Path.Combine(_root, "local", RunId);
        _deployRoot  = Path.Combine(_root, "s2", "deploy");
        _incoming    = Path.Combine(_deployRoot, "incoming");
        _staging     = Path.Combine(_deployRoot, "staging");
        Directory.CreateDirectory(_incoming);
        Directory.CreateDirectory(_staging);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* temp dir */ }
    }

    private DeployConfig Config(params string[] s2Shares) => new()
    {
        ProjectsFolder = "src",
        Servers =
        [
            new ServerConfig { Name = "S1", Hostname = "BOX1", IncomingShare = @"\\10.2.0.1\deploy\incoming" },
            new ServerConfig { Name = "S2", Hostname = "BOX2", IncomingShares = s2Shares.Length > 0 ? s2Shares.ToList() : [_incoming] }
        ],
        Projects =
        [
            new ProjectConfig
            {
                Name = "Web",
                Targets =
                [
                    new TargetConfig { Type = DeployType.Folder, Folder = new FolderConfig { DestinationPath = @"C:\inetpub\ftproot\Web" } },
                    new TargetConfig { Type = DeployType.Iis, Rollback = true,
                        Iis = new IisConfig { SiteName = "ShipSystem", AppPool = "ShipSystem", DeployPath = @"C:\inetpub\ShipSystem" } },
                    new TargetConfig { Type = DeployType.Velopack,
                        Velopack = new VelopackConfig { PackId = "Web", Delivery = VelopackDelivery.PackOnly } }
                ]
            }
        ]
    };

    private static CommitDirectives Srv(string pattern) => CommitDirectives.FromValues(null, null, null, pattern);

    private void PublishLocally()
    {
        var dir = Path.Combine(_stagingRoot, "artifacts", "Web");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Web.dll"), "payload");
    }

    // -- Plan ------------------------------------------------------------------

    [TestMethod]
    public void Plan_GivesOnlyTheChosenServerTheProjectsServerTargets()
    {
        var plan = Shipper.Plan(RunId, "web", Srv("S2"), Config(), "/repo", 0);

        var s2 = plan.SelectedPeers.Single();
        Assert.AreEqual("S2", s2.ServerName);
        CollectionAssert.AreEqual(new[] { DeployType.Folder, DeployType.Iis }, s2.Steps.Select(s => s.Type).ToArray(),
            "Velopack is not server work and never ships");
        Assert.IsTrue(s2.Steps.All(s => s.Artifact == "artifacts/Web"), "every step reads the one --from folder");
        Assert.IsTrue(s2.Steps.Single(s => s.Type == DeployType.Iis).Rollback, "target settings carry over unchanged");
        Assert.IsFalse(plan.Self.Selected, "the shipping machine applies nothing");
    }

    [TestMethod]
    public void Plan_CarriesEveryAddressAndTheHostname()
    {
        var plan = Shipper.Plan(RunId, "Web", Srv("S2"),
            Config(@"\\10.2.0.2\deploy\incoming", @"\\100.64.1.5\deploy\incoming"), "/repo", 0);

        var s2 = plan.SelectedPeers.Single();
        CollectionAssert.AreEqual(new[] { @"\\10.2.0.2\deploy\incoming", @"\\100.64.1.5\deploy\incoming" }, s2.IncomingShares.ToArray());
        Assert.AreEqual("BOX2", s2.Hostname);
    }

    // -- Several addresses -----------------------------------------------------

    [TestMethod]
    public void Ship_FallsBackToTheNextAddressWhenOneDoesNotAnswer()
    {
        PublishLocally();
        var dead = Path.Combine(_root, "nowhere", "deploy", "incoming");
        var plan = Shipper.Plan(RunId, "Web", Srv("S2"), Config(dead, _incoming), "/repo", 0);

        var result = Propagator.Propagate(plan, _stagingRoot, keepRuns: 5, DateTimeOffset.UtcNow).Single();

        Assert.IsTrue(result.Success, result.ErrorMessage);
        Assert.AreEqual(_incoming, result.IncomingShare, "the report names the address actually used");
        Assert.IsTrue(Directory.Exists(Path.Combine(_incoming, RunId)));
    }

    [TestMethod]
    public void Ship_SkipsAnAddressThatReachesAnotherBox()
    {
        PublishLocally();
        var otherRoot     = Path.Combine(_root, "other", "deploy");
        var otherIncoming = Path.Combine(otherRoot, "incoming");
        Directory.CreateDirectory(otherIncoming);
        Directory.CreateDirectory(Path.Combine(otherRoot, "staging"));
        File.WriteAllText(Path.Combine(otherRoot, HostMarker.FileName), """{ "names": ["SOMEONE-ELSE"] }""");
        File.WriteAllText(Path.Combine(_deployRoot, HostMarker.FileName), """{ "names": ["BOX2.corp.local"] }""");

        var plan   = Shipper.Plan(RunId, "Web", Srv("S2"), Config(otherIncoming, _incoming), "/repo", 0);
        var result = Propagator.Propagate(plan, _stagingRoot, keepRuns: 5, DateTimeOffset.UtcNow).Single();

        Assert.IsTrue(result.Success, result.ErrorMessage);
        Assert.AreEqual(0, Directory.GetDirectories(otherIncoming).Length, "nothing may land on the wrong box");
        Assert.IsTrue(Directory.Exists(Path.Combine(_incoming, RunId)), "short-name match: BOX2.corp.local is BOX2");
    }

    [TestMethod]
    public void Ship_RefusesASingleAddressThatReachesAnotherBox()
    {
        PublishLocally();
        File.WriteAllText(Path.Combine(_deployRoot, HostMarker.FileName), """{ "names": ["SOMEONE-ELSE"] }""");

        var plan   = Shipper.Plan(RunId, "Web", Srv("S2"), Config(), "/repo", 0);
        var result = Propagator.Propagate(plan, _stagingRoot, keepRuns: 5, DateTimeOffset.UtcNow).Single();

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.ErrorMessage, "SOMEONE-ELSE");
    }

    [TestMethod]
    public void Ship_FailsListingEveryAddressWhenNoneWorks()
    {
        PublishLocally();
        var a = Path.Combine(_root, "a", "deploy", "incoming");
        var b = Path.Combine(_root, "b", "deploy", "incoming");

        var result = Propagator.Propagate(Shipper.Plan(RunId, "Web", Srv("S2"), Config(a, b), "/repo", 0),
            _stagingRoot, keepRuns: 5, DateTimeOffset.UtcNow).Single();

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.ErrorMessage, a);
        StringAssert.Contains(result.ErrorMessage, b);
    }

    // -- incomingShare JSON ----------------------------------------------------

    [TestMethod]
    public void IncomingShare_ReadsAStringOrAnArray_AndWritesOneAddressAsAString()
    {
        var one  = JsonSerializer.Deserialize<ServerConfig>("""{ "incomingShare": "\\\\a\\deploy\\incoming" }""", JsonOptions.Default)!;
        var many = JsonSerializer.Deserialize<ServerConfig>("""{ "incomingShare": ["\\\\a\\deploy\\incoming", "\\\\b\\deploy\\incoming"] }""", JsonOptions.Default)!;

        CollectionAssert.AreEqual(new[] { @"\\a\deploy\incoming" }, one.IncomingShares);
        CollectionAssert.AreEqual(new[] { @"\\a\deploy\incoming", @"\\b\deploy\incoming" }, many.IncomingShares);
        StringAssert.Contains(JsonSerializer.Serialize(one, JsonOptions.Default), "\"incomingShare\":\"", "existing configs keep their shape");
        Assert.IsFalse(JsonSerializer.Serialize(one, JsonOptions.Default).Contains("IncomingShares"));
    }

    [TestMethod]
    public void Plan_RefusesAnUnknownProjectOrServer()
    {
        Assert.ThrowsException<DeployException>(() => Shipper.Plan(RunId, "Nope", Srv("S2"), Config(), "/repo", 0));
        Assert.ThrowsException<DeployException>(() => Shipper.Plan(RunId, "Web", Srv("S9"), Config(), "/repo", 0));
    }

    // -- Deliver / hold --------------------------------------------------------

    [TestMethod]
    public void Ship_DeliversARunFolderTheAgentWillApply()
    {
        PublishLocally();
        var plan = Shipper.Plan(RunId, "Web", Srv("S2"), Config(), "/repo", 300);

        var result = Propagator.Propagate(plan, _stagingRoot, keepRuns: 5, DateTimeOffset.UtcNow).Single();

        Assert.IsTrue(result.Success, result.ErrorMessage);
        var run = Path.Combine(_incoming, RunId);
        Assert.IsTrue(File.Exists(Path.Combine(run, "artifacts", "Web", "Web.dll")));
        Assert.IsTrue(File.Exists(Path.Combine(run, DeployManifest.FileName)));
        Assert.IsFalse(File.Exists(Path.Combine(run, "result.json")), "result.json is the agent's to write");
    }

    [TestMethod]
    public void Hold_LeavesTheCompleteRunInStaging()
    {
        PublishLocally();
        var plan = Shipper.Plan(RunId, "Web", Srv("S2"), Config(), "/repo", 0);

        var result = Propagator.Propagate(plan, _stagingRoot, keepRuns: 5, DateTimeOffset.UtcNow, hold: true).Single();

        Assert.IsTrue(result.Success, result.ErrorMessage);
        Assert.IsFalse(Directory.Exists(Path.Combine(_incoming, RunId)), "the agent must not see a held run");
        Assert.IsTrue(File.Exists(Path.Combine(_staging, RunId, DeployManifest.FileName)));
        CollectionAssert.AreEqual(new[] { RunId }, Releaser.HeldRuns(_staging));
    }

    // -- Release ---------------------------------------------------------------

    [TestMethod]
    public void Release_RestampsNotBeforeAndMovesTheRunIntoIncoming()
    {
        PublishLocally();
        var plan = Shipper.Plan(RunId, "Web", Srv("S2"), Config(), "/repo", 0);
        Propagator.Propagate(plan, _stagingRoot, keepRuns: 5, DateTimeOffset.UtcNow, hold: true);

        var notBefore = new DateTimeOffset(2026, 12, 5, 3, 0, 0, TimeSpan.Zero);
        var run       = Releaser.Release(Path.Combine(_staging, RunId), _incoming, notBefore);

        Assert.AreEqual(Path.Combine(_incoming, RunId), run);
        Assert.IsFalse(Directory.Exists(Path.Combine(_staging, RunId)));

        var manifest = JsonSerializer.Deserialize<DeployManifest>(
            File.ReadAllText(Path.Combine(run, DeployManifest.FileName)), JsonOptions.Read)!;
        Assert.AreEqual(notBefore, manifest.NotBeforeUtc);
        Assert.AreEqual(2, manifest.Steps.Count, "release changes the time, nothing else");
    }

    [TestMethod]
    public void Release_RefusesToOverwriteARunAlreadyInIncoming()
    {
        Directory.CreateDirectory(Path.Combine(_incoming, RunId));
        var held = Path.Combine(_staging, RunId);
        Directory.CreateDirectory(held);
        File.WriteAllText(Path.Combine(held, DeployManifest.FileName), "{}");

        Assert.ThrowsException<DeployException>(() => Releaser.Release(held, _incoming, DateTimeOffset.UtcNow));
    }

    [TestMethod]
    public void HeldRuns_IgnoresAFolderWithNoManifest()
    {
        Directory.CreateDirectory(Path.Combine(_staging, "20261204-090000-abc1234"));

        Assert.AreEqual(0, Releaser.HeldRuns(_staging).Count, "a half-copied staging folder is not a held run");
    }

    // -- Compress --------------------------------------------------------------

    [TestMethod]
    public void Compress_SendsOneZipPerArtifactInsteadOfTheFolder()
    {
        PublishLocally();
        File.WriteAllText(Path.Combine(_stagingRoot, "artifacts", "Web", "appsettings.json"), "{}");
        var plan = Shipper.Plan(RunId, "Web", Srv("S2"), Config(), "/repo", 0);

        var result = Propagator.Propagate(plan, _stagingRoot, keepRuns: 5, DateTimeOffset.UtcNow, compress: true).Single();

        Assert.IsTrue(result.Success, result.ErrorMessage);
        var run = Path.Combine(_incoming, RunId);
        Assert.IsTrue(File.Exists(Path.Combine(run, "artifacts", "Web.zip")));
        Assert.IsFalse(Directory.Exists(Path.Combine(run, "artifacts", "Web")), "the folder is what the zip replaces");
        Assert.IsFalse(File.Exists(Path.Combine(run, Propagator.ToolFolderName + ".zip")),
            "the tool is never zipped: the agent has to run it");
    }

    [TestMethod]
    public void Expand_RestoresTheArtifactFolderAndRemovesTheZip()
    {
        PublishLocally();
        var plan = Shipper.Plan(RunId, "Web", Srv("S2"), Config(), "/repo", 0);
        Propagator.Propagate(plan, _stagingRoot, keepRuns: 5, DateTimeOffset.UtcNow, compress: true);
        var run = Path.Combine(_incoming, RunId);

        ArtifactZip.ExpandAll(run, plan.SelectedPeers.Single().Steps);

        Assert.AreEqual("payload", File.ReadAllText(Path.Combine(run, "artifacts", "Web", "Web.dll")));
        Assert.IsFalse(File.Exists(Path.Combine(run, "artifacts", "Web.zip")));

        ArtifactZip.ExpandAll(run, plan.SelectedPeers.Single().Steps); // already expanded: a no-op
        Assert.IsTrue(File.Exists(Path.Combine(run, "artifacts", "Web", "Web.dll")));
    }

    [TestMethod]
    public void Expand_LeavesTheZipWhenItIsDamaged()
    {
        var run = Path.Combine(_incoming, RunId);
        Directory.CreateDirectory(Path.Combine(run, "artifacts"));
        File.WriteAllText(Path.Combine(run, "artifacts", "Web.zip"), "not a zip");
        var steps = Shipper.Plan(RunId, "Web", Srv("S2"), Config(), "/repo", 0).SelectedPeers.Single().Steps;

        Assert.ThrowsException<InvalidDataException>(() => ArtifactZip.ExpandAll(run, steps));
        Assert.IsFalse(Directory.Exists(Path.Combine(run, "artifacts", "Web")), "no half-expanded folder");
    }

    // -- Release on the server itself ------------------------------------------

    private string HoldOne()
    {
        PublishLocally();
        Propagator.Propagate(Shipper.Plan(RunId, "Web", Srv("S2"), Config(), "/repo", 0),
            _stagingRoot, keepRuns: 5, DateTimeOffset.UtcNow, hold: true);
        return Path.Combine(_staging, RunId);
    }

    [TestMethod]
    public void Hold_WritesReleaseScriptsThatRunTheToolFromACopy()
    {
        var held = HoldOne();

        var cmd = File.ReadAllText(Path.Combine(held, Propagator.ReleaseCmd));
        var sh  = File.ReadAllText(Path.Combine(held, Propagator.ReleaseSh));

        StringAssert.Contains(cmd, "\r\n", "a .cmd needs CRLF");
        StringAssert.Contains(cmd, "release --run");
        StringAssert.Contains(sh, "release --run");
        StringAssert.Contains(sh, "${1:-}", "shell braces survive the C# raw string");
        Assert.IsFalse(cmd.Contains("\"!RUN!\\tool\\apply.cmd\" release"),
            "the tool must run from a copy: Windows will not move a folder holding a running program");
    }

    [TestMethod]
    public void ReleaseHere_MovesTheRunIntoIncomingAndDropsTheScripts()
    {
        var held = HoldOne();

        Assert.AreEqual(0, Releaser.ReleaseHere(held, wait: 600, discard: false));

        var run = Path.Combine(_incoming, RunId);
        Assert.IsTrue(File.Exists(Path.Combine(run, DeployManifest.FileName)));
        Assert.IsFalse(File.Exists(Path.Combine(run, Propagator.ReleaseCmd)), "a released run is just a run");
        Assert.IsFalse(File.Exists(Path.Combine(run, Propagator.ReleaseSh)));

        var manifest = JsonSerializer.Deserialize<DeployManifest>(
            File.ReadAllText(Path.Combine(run, DeployManifest.FileName)), JsonOptions.Read)!;
        Assert.IsTrue(manifest.NotBeforeUtc > DateTimeOffset.UtcNow.AddSeconds(500), "--wait counts from the release");
    }

    [TestMethod]
    public void ReleaseHere_Discards()
    {
        var held = HoldOne();

        Assert.AreEqual(0, Releaser.ReleaseHere(held + Path.DirectorySeparatorChar, wait: 0, discard: true));

        Assert.IsFalse(Directory.Exists(held));
        Assert.AreEqual(0, Directory.GetDirectories(_incoming).Length);
    }

    [TestMethod]
    public void ReleaseHere_RefusesAFolderOutsideStaging()
    {
        var elsewhere = Path.Combine(_root, "elsewhere", RunId);
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, DeployManifest.FileName), "{}");

        Assert.AreEqual(1, Releaser.ReleaseHere(elsewhere, wait: 0, discard: false));
        Assert.IsTrue(Directory.Exists(elsewhere));
    }
}
