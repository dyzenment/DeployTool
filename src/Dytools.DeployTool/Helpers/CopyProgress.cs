using System.Diagnostics;

namespace Dytools.DeployTool.Helpers;

/// <summary>
/// Copies a list of files while showing which file, how many of how many, bytes of total, the
/// rate and the time left. Used where a copy crosses the network (delivering a run to a server's
/// share), which can take minutes with nothing else on screen. <see cref="Tracker"/> is the same
/// line for other long file-by-file work (compressing a publish folder).
///
/// At a console the progress is one line rewritten in place. When output is redirected (CI, the
/// agent's log) it prints a line at each quarter instead, so a log does not fill with thousands
/// of updates.
/// </summary>
public static class CopyProgress
{
    internal const int BufferSize = 1024 * 1024;

    /// <summary>Every file under <paramref name="sourceDir"/>, paired with its place under <paramref name="destDir"/>.</summary>
    public static List<(string Source, string Dest)> Pairs(string sourceDir, string destDir, Func<string, bool>? include = null) =>
        Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories)
            .Where(f => include?.Invoke(f) ?? true)
            .Select(f => (f, Path.Combine(destDir, Path.GetRelativePath(sourceDir, f))))
            .ToList();

    /// <summary>Copies every pair, overwriting, creating folders as needed, and reports as it goes.</summary>
    public static void Copy(IReadOnlyList<(string Source, string Dest)> files, string label)
    {
        if (files.Count == 0) return;

        var progress = new Tracker(label, files.Count, files.Sum(f => new FileInfo(f.Source).Length));

        for (var i = 0; i < files.Count; i++)
        {
            var (source, dest) = files[i];
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

            progress.StartFile(i + 1, Path.GetFileName(source));

            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize))
            using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize))
                progress.Pump(input, output);

            // File.Copy keeps the modified time; a stream copy has to put it back.
            File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(source));
        }

        progress.Finish();
    }

    /// <summary>One progress line over a known set of files and bytes.</summary>
    public sealed class Tracker
    {
        private static readonly TimeSpan RedrawEvery = TimeSpan.FromMilliseconds(150);

        private readonly string _label;
        private readonly int _fileCount;
        private readonly long _total;
        private readonly bool _interactive = !Console.IsOutputRedirected;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly byte[] _buffer = new byte[BufferSize];
        private TimeSpan _lastDraw = TimeSpan.MinValue;
        private int _nextQuarter = 1;
        private int _fileNumber;
        private string _name = string.Empty;
        private long _done;

        public Tracker(string label, int fileCount, long totalBytes)
        {
            _label     = label;
            _fileCount = fileCount;
            _total     = totalBytes;
        }

        public void StartFile(int fileNumber, string name)
        {
            _fileNumber = fileNumber;
            _name       = name;
            Report(force: true);
        }

        /// <summary>Copies <paramref name="input"/> to <paramref name="output"/>, counting the bytes read.</summary>
        public void Pump(Stream input, Stream output)
        {
            int read;
            while ((read = input.Read(_buffer, 0, _buffer.Length)) > 0)
            {
                output.Write(_buffer, 0, read);
                _done += read;
                Report(force: false);
            }
        }

        /// <summary>Replaces the progress line with a summary. <paramref name="extra"/> is appended to it.</summary>
        public void Finish(string? extra = null)
        {
            var elapsed = _clock.Elapsed;
            var summary = $"    ✓ {_label}: {_fileCount} files, {Size(_total)} in {Time(elapsed)} " +
                          $"({Rate(_total, elapsed, minSeconds: 0.001)}){extra}";
            if (_interactive)
            {
                Draw(summary);
                Console.WriteLine();
            }
            else
            {
                Console.WriteLine(summary);
            }
        }

        private void Report(bool force)
        {
            if (_interactive)
            {
                if (!force && _clock.Elapsed - _lastDraw < RedrawEvery) return;
                _lastDraw = _clock.Elapsed;
                Draw(Line(_label, _fileNumber, _fileCount, _done, _total, _clock.Elapsed, _name));
            }
            else if (_total > 0 && _done * 4 >= _total * _nextQuarter && _nextQuarter < 4)
            {
                _nextQuarter++;
                Console.WriteLine(Line(_label, _fileNumber, _fileCount, _done, _total, _clock.Elapsed, null));
            }
        }
    }

    internal static string Line(string label, int fileNumber, int fileCount, long done, long total, TimeSpan elapsed, string? name)
    {
        var left = done > 0 && elapsed.TotalSeconds >= 1 && total > done
            ? $"  ~{Time(TimeSpan.FromSeconds((total - done) / (done / elapsed.TotalSeconds)))} left"
            : string.Empty;

        return $"    {label} {fileNumber}/{fileCount}  {Size(done)}/{Size(total)}  {Rate(done, elapsed)}{left}" +
               (name is null ? string.Empty : $"  {name}");
    }

    private static void Draw(string line)
    {
        int width;
        try { width = Math.Max(20, Console.WindowWidth - 1); }
        catch { width = 119; }

        if (line.Length > width) line = line[..(width - 1)] + "…";
        Console.Write("\r" + line.PadRight(width));
    }

    internal static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024d:0} KB",
        _           => $"{bytes} B"
    };

    // The first half second of a copy says little about its rate, so the live line waits.
    private static string Rate(long bytes, TimeSpan elapsed, double minSeconds = 0.5) =>
        elapsed.TotalSeconds < minSeconds ? "-- MB/s" : $"{Size((long)(bytes / elapsed.TotalSeconds))}/s";

    internal static string Time(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
}
