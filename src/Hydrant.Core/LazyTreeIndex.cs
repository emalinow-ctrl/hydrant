using System.Collections.Frozen;
using System.Text;

namespace Hydrant.Core;

public sealed record VirtualChildDirectory(string Name, string RelativePath);

public sealed record VirtualDirectoryNode(
    string RelativePath,
    IReadOnlyList<VirtualChildDirectory> Directories,
    IReadOnlyList<StoreManifestEntry> Files);

/// <summary>
/// Indexes a flat <see cref="StoreManifest"/> into an O(1) per-directory lookup table for
/// <c>--lazy-tree</c> (<c>CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS</c>) on-demand directory virtualization.
/// </summary>
public sealed class LazyTreeIndex
{
    private static ReadOnlySpan<byte> DirMagic => "HYDD:"u8;

    private readonly FrozenDictionary<string, VirtualDirectoryNode> _nodes;

    public int TotalFiles { get; }
    public int TotalDirectories => Math.Max(0, _nodes.Count - 1);

    private LazyTreeIndex(FrozenDictionary<string, VirtualDirectoryNode> nodes, int totalFiles)
    {
        _nodes = nodes;
        TotalFiles = totalFiles;
    }

    public static LazyTreeIndex Build(StoreManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var childDirs = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [string.Empty] = new(StringComparer.OrdinalIgnoreCase),
        };
        var childFiles = new Dictionary<string, List<StoreManifestEntry>>(StringComparer.OrdinalIgnoreCase)
        {
            [string.Empty] = [],
        };

        int fileCount = 0;
        foreach (StoreManifestEntry entry in manifest.Files)
        {
            string norm = NormalizeRelPath(entry.RelativePath);
            if (norm.Length == 0)
            {
                continue;
            }

            fileCount++;
            int lastSlash = norm.LastIndexOf('/');
            string parentDir = lastSlash < 0 ? string.Empty : norm[..lastSlash];

            EnsureDirectoryChain(parentDir, childDirs, childFiles);
            childFiles[parentDir].Add(entry);
        }

        var built = new Dictionary<string, VirtualDirectoryNode>(childDirs.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (dir, subNames) in childDirs)
        {
            var dirs = subNames
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Select(name => new VirtualChildDirectory(
                    name,
                    dir.Length == 0 ? name : $"{dir}/{name}"))
                .ToArray();

            var files = childFiles.TryGetValue(dir, out var fList)
                ? fList.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray()
                : [];

            built[dir] = new VirtualDirectoryNode(dir, dirs, files);
        }

        return new LazyTreeIndex(built.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase), fileCount);
    }

    public bool TryGetDirectory(string relativeDirectory, out VirtualDirectoryNode node)
    {
        string key = NormalizeRelPath(relativeDirectory);
        return _nodes.TryGetValue(key, out node!);
    }

    public static byte[] EncodeDirectoryIdentity(string relativeDirectory)
    {
        string norm = NormalizeRelPath(relativeDirectory);
        int utf8Len = Encoding.UTF8.GetByteCount(norm);
        byte[] blob = new byte[DirMagic.Length + utf8Len];
        DirMagic.CopyTo(blob);
        Encoding.UTF8.GetBytes(norm, blob.AsSpan(DirMagic.Length));
        return blob;
    }

    public static bool TryDecodeDirectoryIdentity(ReadOnlySpan<byte> blob, out string relativeDirectory)
    {
        if (blob.Length >= DirMagic.Length && blob[..DirMagic.Length].SequenceEqual(DirMagic))
        {
            relativeDirectory = NormalizeRelPath(Encoding.UTF8.GetString(blob[DirMagic.Length..]));
            return true;
        }
        relativeDirectory = string.Empty;
        return false;
    }

    public static bool TryResolveRelativeDirectory(
        string syncRootFullPath,
        string? volumeDosName,
        string? normalizedPath,
        out string relativeDirectory)
    {
        relativeDirectory = string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return false;
        }

        string candidate = !string.IsNullOrWhiteSpace(volumeDosName) &&
                           !normalizedPath.StartsWith(volumeDosName, StringComparison.OrdinalIgnoreCase)
            ? volumeDosName.TrimEnd('\\', '/') + "\\" + normalizedPath.TrimStart('\\', '/')
            : normalizedPath;

        string root = syncRootFullPath.Replace('/', '\\').TrimEnd('\\');
        string candNorm = candidate.Replace('/', '\\').TrimEnd('\\');

        if (string.Equals(candNorm, root, StringComparison.OrdinalIgnoreCase))
        {
            relativeDirectory = string.Empty;
            return true;
        }

        if (candNorm.Length > root.Length &&
            candNorm.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            candNorm[root.Length] == '\\')
        {
            relativeDirectory = NormalizeRelPath(candNorm[(root.Length + 1)..]);
            return true;
        }

        // Also handle volume-guid or drive-stripped NormalizedPath (e.g. "\Users\...\Root\sub")
        int colonIdx = root.IndexOf(':');
        if (colonIdx >= 0)
        {
            string rootNoDrive = root[(colonIdx + 1)..];
            if (string.Equals(candNorm, rootNoDrive, StringComparison.OrdinalIgnoreCase))
            {
                relativeDirectory = string.Empty;
                return true;
            }
            if (candNorm.Length > rootNoDrive.Length &&
                candNorm.StartsWith(rootNoDrive, StringComparison.OrdinalIgnoreCase) &&
                candNorm[rootNoDrive.Length] == '\\')
            {
                relativeDirectory = NormalizeRelPath(candNorm[(rootNoDrive.Length + 1)..]);
                return true;
            }
        }

        return false;
    }

    public static string NormalizeRelPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }
        string p = path.Replace('\\', '/').Trim().Trim('/');
        if (p.Length == 0)
        {
            return string.Empty;
        }
        string[] parts = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return string.Join('/', parts);
    }

    private static void EnsureDirectoryChain(
        string relativeDir,
        Dictionary<string, HashSet<string>> childDirs,
        Dictionary<string, List<StoreManifestEntry>> childFiles)
    {
        if (relativeDir.Length == 0)
        {
            return;
        }

        string[] parts = relativeDir.Split('/');
        string current = string.Empty;
        foreach (string part in parts)
        {
            string next = current.Length == 0 ? part : $"{current}/{part}";
            childDirs[current].Add(part);
            if (!childDirs.ContainsKey(next))
            {
                childDirs[next] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                childFiles[next] = [];
            }
            current = next;
        }
    }
}
