using System.IO.Compression;
using Dytools.DeployTool.Models.Manifest;

namespace Dytools.DeployTool.Helpers;

/// <summary>
/// `ship --compress`: an artifact folder travels as one zip beside where the folder would be
/// (artifacts/Web.zip for artifacts/Web), and the agent expands it just before applying.
///
/// No manifest field marks it: a step's artifact folder that is missing while its .zip is present
/// is the whole signal, so a run folder looks exactly as it always did once expanded. The tool
/// that applies a run must be one that knows this - which the run's own tool is, and so is any
/// newer one. A pending compressed run applied by an older tool fails on the missing folder.
/// </summary>
public static class ArtifactZip
{
    public const string Extension = ".zip";

    /// <summary>Zips the contents of <paramref name="folder"/> (not the folder itself) into <paramref name="zipPath"/>.</summary>
    public static void Create(string folder, string zipPath)
    {
        var files    = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToList();
        var progress = new CopyProgress.Tracker("compressing", files.Count, files.Sum(f => new FileInfo(f).Length));

        // Written under another name and renamed, so a cancelled run never leaves a short zip
        // that a later ship would take for a finished one.
        var partial = zipPath + ".partial";
        File.Delete(partial);

        using (var zipStream = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, CopyProgress.BufferSize))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];
                progress.StartFile(i + 1, Path.GetFileName(file));

                var entry = archive.CreateEntry(Path.GetRelativePath(folder, file).Replace('\\', '/'), CompressionLevel.Optimal);
                entry.LastWriteTime = File.GetLastWriteTime(file);

                using var input  = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, CopyProgress.BufferSize);
                using var output = entry.Open();
                progress.Pump(input, output);
            }
        }

        File.Move(partial, zipPath, overwrite: true);
        progress.Finish($" → {CopyProgress.Size(new FileInfo(zipPath).Length)}");
    }

    /// <summary>
    /// Expands every step artifact that arrived zipped. Extracts beside the target and renames,
    /// so an interrupted expand leaves the zip in place and the next poll starts over.
    /// </summary>
    public static void ExpandAll(string runFolder, IEnumerable<ApplyStep> steps)
    {
        var artifacts = steps
            .Select(s => s.Artifact)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var relative in artifacts)
        {
            var folder = Path.Combine(runFolder, relative.Replace('/', Path.DirectorySeparatorChar));
            var zip    = folder + Extension;
            if (Directory.Exists(folder) || !File.Exists(zip)) continue;

            var partial = folder + ".partial";
            if (Directory.Exists(partial)) Directory.Delete(partial, recursive: true);

            Extract(zip, partial, $"expanding {relative}{Extension}");
            Directory.Move(partial, folder);
            File.Delete(zip);
        }
    }

    private static void Extract(string zip, string destination, string label)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)) + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zip);
        var files    = archive.Entries.Where(e => !e.FullName.EndsWith('/')).ToList();
        var progress = new CopyProgress.Tracker(label, files.Count, files.Sum(e => e.Length));

        Directory.CreateDirectory(root);
        for (var i = 0; i < files.Count; i++)
        {
            var entry = files[i];
            var path  = Path.GetFullPath(Path.Combine(root, entry.FullName));

            // A zip may name any path; only this run's folder is ours to write.
            if (!path.StartsWith(root, StringComparison.Ordinal))
                throw new InvalidDataException($"Zip entry '{entry.FullName}' points outside the artifact folder.");

            progress.StartFile(i + 1, entry.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            using (var input = entry.Open())
            using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, CopyProgress.BufferSize))
                progress.Pump(input, output);

            File.SetLastWriteTime(path, entry.LastWriteTime.DateTime);
        }

        progress.Finish();
    }
}
