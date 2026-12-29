namespace Hydrant.Core;

/// <summary>
/// Centralized path and filename validation defending against Zip Slip / Tar Slip, drive-letter
/// injection, NTFS Alternate Data Streams (<c>:</c>), Windows reserved DOS device names
/// (<c>CON</c>, <c>NUL</c>, <c>COM1</c>, etc.), trailing dot/space extension spoofing,
/// Unicode bidi RLO spoofing (<c>U+202E</c>), and excessive path depth.
/// </summary>
public static class PathSecurity
{
    public const int MaxPathSegments = 32;
    public const int MaxSegmentLength = 255;

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Validates and normalizes an untrusted remote relative path (from HTTP manifests,
    /// HuggingFace repos, S3 keys, ZIP/TAR entries, or Google Drive).
    /// Throws <see cref="InvalidDataException"/> if any segment violates Windows/NTFS safety rules.
    /// </summary>
    public static string ValidateAndNormalizeRelativePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new InvalidDataException("Empty relative path.");
        }

        string p = rawPath.Replace('\\', '/');
        // Reject UNC or absolute drive paths before stripping leading slashes
        if (p.StartsWith("//", StringComparison.Ordinal) || (p.Length >= 2 && p[1] == ':'))
        {
            throw new InvalidDataException($"Absolute or drive-qualified path rejected: '{rawPath}'.");
        }

        p = p.TrimStart('/');
        string[] segments = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Length > MaxPathSegments)
        {
            throw new InvalidDataException($"Path has invalid segment count ({segments.Length}): '{rawPath}'.");
        }

        for (int i = 0; i < segments.Length; i++)
        {
            ValidateSegment(segments[i], rawPath);
        }

        return string.Join('/', segments);
    }

    public static void ValidateSegment(string segment, string fullContext)
    {
        if (string.IsNullOrEmpty(segment) || segment.Length > MaxSegmentLength)
        {
            throw new InvalidDataException($"Invalid path segment length in '{fullContext}'.");
        }

        if (segment is "." or "..")
        {
            throw new InvalidDataException($"Path traversal segment '{segment}' rejected in '{fullContext}'.");
        }

        // Windows silently strips trailing dots and spaces, enabling collision/extension spoofing
        if (segment[^1] is '.' or ' ')
        {
            throw new InvalidDataException($"Trailing dot or space rejected in path segment '{segment}' ('{fullContext}').");
        }

        foreach (char c in segment)
        {
            // Control chars, NTFS ADS colon, wildcards, quotes, pipes, angle brackets, Unicode bidi overrides
            if (c < 0x20 ||
                c is ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\u007F' ||
                IsBidiOverride(c))
            {
                throw new InvalidDataException($"Unsafe character U+{(int)c:X4} rejected in path '{fullContext}'.");
            }
        }

        // Check DOS reserved device names (both bare "NUL" and with extension "NUL.txt")
        int dot = segment.IndexOf('.');
        string stem = dot >= 0 ? segment[..dot] : segment;
        if (ReservedWindowsNames.Contains(stem))
        {
            throw new InvalidDataException($"Reserved Windows device name '{segment}' rejected in '{fullContext}'.");
        }
    }

    /// <summary>
    /// Sanitizes an untrusted single filename (e.g., from Google Drive) into a safe Windows filename.
    /// </summary>
    public static string SanitizeFileNameSegment(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "unnamed";
        }

        Span<char> buf = name.Length <= 255 ? stackalloc char[name.Length] : new char[MaxSegmentLength];
        int len = Math.Min(name.Length, buf.Length);
        for (int i = 0; i < len; i++)
        {
            char c = name[i];
            if (c < 0x20 || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\u007F' || IsBidiOverride(c))
            {
                buf[i] = '_';
            }
            else
            {
                buf[i] = c;
            }
        }

        string clean = new string(buf[..len]).Trim().TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(clean) || clean is "." or "..")
        {
            return "unnamed";
        }

        int dot = clean.IndexOf('.');
        string stem = dot >= 0 ? clean[..dot] : clean;
        if (ReservedWindowsNames.Contains(stem))
        {
            clean = "_" + clean;
        }
        return clean;
    }

    /// <summary>
    /// Verifies that combining <paramref name="rootDir"/> and <paramref name="relativePath"/> stays
    /// strictly inside <paramref name="rootDir"/> after full canonicalization.
    /// </summary>
    public static string CombineStrictlyUnderRoot(string rootDir, string relativePath)
    {
        string normalizedRel = ValidateAndNormalizeRelativePath(relativePath);
        string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string combined = Path.GetFullPath(Path.Combine(fullRoot, normalizedRel.Replace('/', Path.DirectorySeparatorChar)));

        string rootPrefix = fullRoot + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Resolved path '{combined}' escapes sync root '{fullRoot}'.");
        }
        return combined;
    }

    /// <summary>
    /// Rejects dangerous Windows system directories as mount sync roots.
    /// </summary>
    public static void ValidateSyncRootPath(string syncRootPath)
    {
        string full = Path.GetFullPath(syncRootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Refusing to mount directly on volume root '{syncRootPath}'. Choose a dedicated subdirectory.");
        }

        if (OperatingSystem.IsWindows())
        {
            string? winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string? progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string? progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string? systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);

            string[] forbidden = [winDir, progFiles, progFilesX86, systemDir];
            foreach (string? dir in forbidden)
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string norm = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
                if (string.Equals(full, norm, StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(norm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Refusing to register sync root inside protected Windows directory '{norm}'.");
                }
            }
        }
    }

    private static bool IsBidiOverride(char c) =>
        (c >= '\u202A' && c <= '\u202E') || // LRE, RLE, PDF, LRO, RLO
        (c >= '\u2066' && c <= '\u2069');   // LRI, RLI, FSI, PDI
}
