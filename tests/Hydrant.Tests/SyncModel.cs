using System.Text;

namespace Hydrant.Tests;

/// <summary>
/// The user's side of a sync test. Every edit writes a version with its own number, and the model remembers which
/// versions some user has replaced or deleted while looking at them. All others must still exist at the end.
/// </summary>
internal sealed class SyncModel(Random rng)
{
    private static readonly string[] Names = ["a.txt", "b.txt", "c", "dir/a.txt", "dir/d.bin", "dir/sub/e.txt"];
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly List<string> _written = [];
    private readonly HashSet<int> _seenAndReplaced = [];
    private long _seconds;

    public List<string> Trace { get; } = [];

    public int Versions => _written.Count;

    public double BigFiles { get; init; } = 0.03;

    /// <summary>A clock that moves 0 to 3 seconds per call, so conflict-copy names sometimes meet in one second.</summary>
    public DateTime Now() => Start.AddSeconds(Interlocked.Add(ref _seconds, rng.Next(4)));

    /// <summary>One random edit, delete or rename in <paramref name="root"/>.</summary>
    public void Act(string device, string root)
    {
        string[] files = [.. Files(root).Order(StringComparer.Ordinal)];
        string path = files.Length > 0 && rng.Next(2) == 0 ? files[rng.Next(files.Length)] : Names[rng.Next(Names.Length)];
        string full = Path.Combine(root, path);
        int? seen = File.Exists(full) ? VersionOf(full) : null;
        int what = rng.Next(10);
        try
        {
            if (what < 7 || seen is null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                int id = _written.Count;
                string text = $"v{id:D6}|";
                // Most versions have the same size, so only the time tells them apart.
                int size = rng.NextDouble() < BigFiles ? 9 * 1024 * 1024 : rng.Next(3) == 0 ? 100 + rng.Next(5000) : text.Length;
                byte[] data = new byte[size];
                Encoding.ASCII.GetBytes(text, data);
                File.WriteAllBytes(full, data);
                File.SetLastWriteTimeUtc(full, Start.AddSeconds(_seconds).AddTicks(id + 1));
                _written.Add($"{device}:{path}");
                Trace.Add($"{device} writes v{id} to {path}" + (seen is null ? "" : $" over v{seen}"));
            }
            else if (what < 9)
            {
                File.Delete(full);
                Trace.Add($"{device} deletes {path} (v{seen})");
            }
            else
            {
                string to = $"{Path.GetDirectoryName(path)!.Replace('\\', '/')}/moved{rng.Next(3)}.txt".TrimStart('/');
                if (!File.Exists(Path.Combine(root, to)))
                {
                    File.Move(full, Path.Combine(root, to));
                    Trace.Add($"{device} renames {path} to {to} (v{seen})");
                }
                return;
            }
            if (seen is { } s)
            {
                _seenAndReplaced.Add(s);
            }
        }
        catch (IOException ex)
        {
            Trace.Add($"{device} could not change {path}: {ex.Message}");
        }
    }

    /// <summary>Versions nobody replaced or deleted that are in none of <paramref name="left"/>.</summary>
    public List<string> Lost(IEnumerable<int> left)
    {
        var have = left.ToHashSet();
        return [.. Enumerable.Range(0, _written.Count).Where(v => !_seenAndReplaced.Contains(v) && !have.Contains(v)).Select(v => $"v{v} ({_written[v]})")];
    }

    public static IEnumerable<string> Files(string root)
        => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(f => !Path.GetFileName(f).StartsWith(".hydrant-", StringComparison.Ordinal));

    /// <summary>Path to version for everything in a synced folder.</summary>
    public static SortedDictionary<string, int> Tree(string root)
        => new(Files(root).ToDictionary(f => f, f => VersionOf(Path.Combine(root, f))), StringComparer.Ordinal);

    public static int VersionOf(byte[] data) => int.Parse(Encoding.ASCII.GetString(data, 1, 6));

    private static int VersionOf(string full)
    {
        var head = new byte[8];
        using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        fs.ReadExactly(head);
        return VersionOf(head);
    }

    public static string Show(IEnumerable<KeyValuePair<string, int>> tree)
        => string.Join(", ", tree.Select(kv => $"{kv.Key}=v{kv.Value}"));
}
