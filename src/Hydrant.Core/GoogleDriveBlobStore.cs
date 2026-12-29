using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hydrant.Core;

public sealed record GoogleDriveFileItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("mimeType")] string MimeType,
    [property: JsonPropertyName("size")] string? Size,
    [property: JsonPropertyName("modifiedTime")] string? ModifiedTime,
    [property: JsonPropertyName("md5Checksum")] string? Md5Checksum);

public sealed record GoogleDriveFileListResponse(
    [property: JsonPropertyName("nextPageToken")] string? NextPageToken,
    [property: JsonPropertyName("files")] List<GoogleDriveFileItem>? Files);

public sealed record GoogleOAuthDeviceCodeResponse(
    [property: JsonPropertyName("device_code")] string DeviceCode,
    [property: JsonPropertyName("user_code")] string UserCode,
    [property: JsonPropertyName("verification_url")] string VerificationUrl,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("interval")] int Interval);

public sealed record GoogleOAuthTokenResponse(
    [property: JsonPropertyName("access_token")] string? AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("token_type")] string? TokenType,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("error_description")] string? ErrorDescription);

public sealed record CachedGoogleToken(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("expires_utc")] DateTimeOffset ExpiresUtc);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(GoogleDriveFileItem))]
[JsonSerializable(typeof(GoogleDriveFileListResponse))]
[JsonSerializable(typeof(GoogleOAuthDeviceCodeResponse))]
[JsonSerializable(typeof(GoogleOAuthTokenResponse))]
[JsonSerializable(typeof(CachedGoogleToken))]
public sealed partial class GoogleDriveJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Pure .NET 11 NativeAOT Google Drive API v3 client and <see cref="IBlobStore"/> adapter.
/// Recursively enumerates a Drive folder (or "root") into Hydrant placeholders with zero payload
/// downloaded up front, then serves byte-range reads through <see cref="HttpRangeBlobStore"/>
/// and <see cref="RawHttpRangeClient"/> (zero-copy StreamingConn cursors + keep-alive TLS).
/// </summary>
public sealed class GoogleDriveBlobStore : IBlobStore, IDisposable
{
    public const string DefaultApiBaseUrl = "https://www.googleapis.com/drive/v3";
    public const string DefaultOAuthDeviceCodeUrl = "https://oauth2.googleapis.com/device/code";
    public const string DefaultOAuthTokenUrl = "https://oauth2.googleapis.com/token";
    public const string DriveReadOnlyScope = "https://www.googleapis.com/auth/drive.readonly";
    private const string FolderMimeType = "application/vnd.google-apps.folder";
    private const string GoogleAppsPrefix = "application/vnd.google-apps.";

    private readonly HttpRangeBlobStore _inner;

    public StoreManifest Manifest => _inner.Manifest;
    public int SkippedVirtualDocs { get; }

    private GoogleDriveBlobStore(HttpRangeBlobStore inner, int skippedVirtualDocs)
    {
        _inner = inner;
        SkippedVirtualDocs = skippedVirtualDocs;
    }

    public static string DefaultTokenCachePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Hydrant",
            "gdrive-token.json");

    /// <summary>
    /// Resolves a usable OAuth2 Bearer access token from an explicit token, cached token file
    /// (refreshing via <c>refresh_token</c> if expired), or interactive OAuth 2.0 Device Flow.
    /// </summary>
    public static async Task<string> ResolveAccessTokenAsync(
        string? explicitToken,
        string? clientId,
        string? clientSecret,
        string? tokenCachePath,
        TextWriter? promptOutput = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(explicitToken))
        {
            return explicitToken.Trim();
        }

        string? envToken = Environment.GetEnvironmentVariable("HYDRANT_GDRIVE_TOKEN");
        if (!string.IsNullOrWhiteSpace(envToken))
        {
            return envToken.Trim();
        }

        string cachePath = string.IsNullOrWhiteSpace(tokenCachePath) ? DefaultTokenCachePath : tokenCachePath;
        CachedGoogleToken? cached = TryLoadCachedToken(cachePath);
        if (cached is not null && cached.ExpiresUtc > DateTimeOffset.UtcNow.AddMinutes(2))
        {
            return cached.AccessToken;
        }

        string? cid = !string.IsNullOrWhiteSpace(clientId)
            ? clientId.Trim()
            : Environment.GetEnvironmentVariable("HYDRANT_GDRIVE_CLIENT_ID")?.Trim();
        string? csec = !string.IsNullOrWhiteSpace(clientSecret)
            ? clientSecret.Trim()
            : Environment.GetEnvironmentVariable("HYDRANT_GDRIVE_CLIENT_SECRET")?.Trim();

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        if (cached is not null && !string.IsNullOrWhiteSpace(cached.RefreshToken) && !string.IsNullOrWhiteSpace(cid))
        {
            var refreshed = await RefreshAccessTokenAsync(http, cid, csec, cached.RefreshToken, cancellationToken).ConfigureAwait(false);
            if (refreshed is not null)
            {
                SaveCachedToken(cachePath, refreshed);
                return refreshed.AccessToken;
            }
        }

        if (string.IsNullOrWhiteSpace(cid))
        {
            throw new InvalidOperationException(
                "Missing Google Drive credentials. Pass --token <ACCESS_TOKEN> (or set HYDRANT_GDRIVE_TOKEN), " +
                "or pass --oauth-client <CLIENT_ID> [--oauth-secret <SECRET>] to sign in via OAuth 2.0 Device Flow.");
        }

        CachedGoogleToken fresh = await RunDeviceFlowAsync(http, cid, csec, promptOutput ?? Console.Out, cancellationToken).ConfigureAwait(false);
        SaveCachedToken(cachePath, fresh);
        return fresh.AccessToken;
    }

    public static async Task<GoogleDriveBlobStore> OpenAsync(
        string folderIdOrRoot,
        string accessToken,
        Uri? apiBaseUri = null,
        bool useRawClient = true,
        int maxDepth = 8,
        CancellationToken cancellationToken = default,
        HttpClientMode? clientMode = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderIdOrRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        string baseStr = (apiBaseUri?.AbsoluteUri ?? DefaultApiBaseUrl).TrimEnd('/');
        string rootId = folderIdOrRoot.Trim();

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Hydrant/0.8.0");

        var entries = new List<RemoteHttpResolvedEntry>();
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int skippedVirtual = 0;

        var queue = new Queue<(string FolderId, string Prefix, int Depth)>();
        queue.Enqueue((rootId, string.Empty, 0));

        while (queue.Count > 0)
        {
            var (folderId, prefix, depth) = queue.Dequeue();
            string? pageToken = null;

            do
            {
                string query = $"'{EscapeDriveQuery(folderId)}' in parents and trashed = false";
                var urlBuilder = new StringBuilder(baseStr);
                urlBuilder.Append("/files?q=").Append(Uri.EscapeDataString(query));
                urlBuilder.Append("&fields=nextPageToken,files(id,name,mimeType,size,modifiedTime,md5Checksum)");
                urlBuilder.Append("&pageSize=1000&supportsAllDrives=true&includeItemsFromAllDrives=true");
                if (!string.IsNullOrEmpty(pageToken))
                {
                    urlBuilder.Append("&pageToken=").Append(Uri.EscapeDataString(pageToken));
                }

                using HttpResponseMessage resp = await http.GetAsync(urlBuilder.ToString(), cancellationToken).ConfigureAwait(false);
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new CloudStoreException(
                        CloudStatus.STATUS_CLOUD_FILE_ACCESS_DENIED,
                        $"Google Drive API returned HTTP {(int)resp.StatusCode} listing folder '{folderId}'. Check your OAuth token/scope.");
                }
                resp.EnsureSuccessStatusCode();

                string json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                GoogleDriveFileListResponse? page = JsonSerializer.Deserialize(json, GoogleDriveJsonContext.Default.GoogleDriveFileListResponse);
                pageToken = page?.NextPageToken;

                if (page?.Files is null)
                {
                    continue;
                }

                foreach (GoogleDriveFileItem item in page.Files)
                {
                    if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Name))
                    {
                        continue;
                    }

                    string safeName = SanitizeFileName(item.Name);
                    string relPath = string.IsNullOrEmpty(prefix) ? safeName : $"{prefix}/{safeName}";

                    if (string.Equals(item.MimeType, FolderMimeType, StringComparison.OrdinalIgnoreCase))
                    {
                        if (depth < maxDepth)
                        {
                            queue.Enqueue((item.Id, relPath, depth + 1));
                        }
                        continue;
                    }

                    if (item.MimeType.StartsWith(GoogleAppsPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        skippedVirtual++;
                        continue;
                    }

                    if (!long.TryParse(item.Size, out long size) || size < 0)
                    {
                        continue;
                    }

                    relPath = MakeUniquePath(relPath, item.Id, usedPaths);
                    string shaHex = ComputeDeterministicIdentityHex(item.Id, size, item.Md5Checksum);
                    var mediaUrl = new Uri($"{baseStr}/files/{Uri.EscapeDataString(item.Id)}?alt=media&supportsAllDrives=true&acknowledgeAbuse=true");

                    entries.Add(new RemoteHttpResolvedEntry(
                        IdHex: shaHex,
                        RelativePath: relPath,
                        Url: mediaUrl,
                        Size: size,
                        StrongETag: null));
                }
            }
            while (!string.IsNullOrEmpty(pageToken));
        }

        if (entries.Count == 0)
        {
            throw new InvalidOperationException($"No mountable binary files found in Google Drive folder '{rootId}'.");
        }

        HttpClientMode effectiveMode = clientMode ?? (useRawClient ? HttpClientMode.Raw : HttpClientMode.Sockets);
        var inner = HttpRangeBlobStore.FromResolved(entries, bearerToken: accessToken, clientMode: effectiveMode);
        return new GoogleDriveBlobStore(inner, skippedVirtual);
    }

    public ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        => _inner.ReadRangeAsync(sha256Hex, offset, length, cancellationToken);

    public ValueTask<int> ReadRangeAsync(string sha256Hex, long offset, Memory<byte> destination, CancellationToken cancellationToken)
        => _inner.ReadRangeAsync(sha256Hex, offset, destination, cancellationToken);

    public void Dispose() => _inner.Dispose();

    private static async Task<CachedGoogleToken?> RefreshAccessTokenAsync(
        HttpClient http,
        string clientId,
        string? clientSecret,
        string refreshToken,
        CancellationToken ct)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("client_id", clientId),
            new("refresh_token", refreshToken),
            new("grant_type", "refresh_token"),
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            fields.Add(new("client_secret", clientSecret));
        }

        using var content = new FormUrlEncodedContent(fields);
        using HttpResponseMessage resp = await http.PostAsync(DefaultOAuthTokenUrl, content, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }
        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        GoogleOAuthTokenResponse? tok = JsonSerializer.Deserialize(json, GoogleDriveJsonContext.Default.GoogleOAuthTokenResponse);
        if (tok is null || string.IsNullOrWhiteSpace(tok.AccessToken))
        {
            return null;
        }
        return new CachedGoogleToken(
            tok.AccessToken,
            string.IsNullOrWhiteSpace(tok.RefreshToken) ? refreshToken : tok.RefreshToken,
            DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, tok.ExpiresIn)));
    }

    private static async Task<CachedGoogleToken> RunDeviceFlowAsync(
        HttpClient http,
        string clientId,
        string? clientSecret,
        TextWriter output,
        CancellationToken ct)
    {
        using var reqContent = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("client_id", clientId),
            new KeyValuePair<string, string>("scope", DriveReadOnlyScope),
        ]);
        using HttpResponseMessage codeResp = await http.PostAsync(DefaultOAuthDeviceCodeUrl, reqContent, ct).ConfigureAwait(false);
        codeResp.EnsureSuccessStatusCode();

        string codeJson = await codeResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        GoogleOAuthDeviceCodeResponse device = JsonSerializer.Deserialize(codeJson, GoogleDriveJsonContext.Default.GoogleOAuthDeviceCodeResponse)
            ?? throw new InvalidOperationException("Google OAuth device code response was empty.");

        output.WriteLine();
        output.WriteLine("Google Drive sign-in required:");
        output.WriteLine($"  1. Open:  {device.VerificationUrl}");
        output.WriteLine($"  2. Code:  {device.UserCode}");
        output.WriteLine("Waiting for authorization...");

        int intervalSec = Math.Max(3, device.Interval);
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, device.ExpiresIn));

        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
            var pollFields = new List<KeyValuePair<string, string>>
            {
                new("client_id", clientId),
                new("device_code", device.DeviceCode),
                new("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
            };
            if (!string.IsNullOrWhiteSpace(clientSecret))
            {
                pollFields.Add(new("client_secret", clientSecret));
            }
            using var pollContent = new FormUrlEncodedContent(pollFields);
            using HttpResponseMessage pollResp = await http.PostAsync(DefaultOAuthTokenUrl, pollContent, ct).ConfigureAwait(false);
            string pollJson = await pollResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            GoogleOAuthTokenResponse? tok = JsonSerializer.Deserialize(pollJson, GoogleDriveJsonContext.Default.GoogleOAuthTokenResponse);

            if (tok is not null && !string.IsNullOrWhiteSpace(tok.AccessToken))
            {
                output.WriteLine("Google Drive authorization succeeded.");
                return new CachedGoogleToken(
                    tok.AccessToken,
                    tok.RefreshToken,
                    DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, tok.ExpiresIn)));
            }

            if (string.Equals(tok?.Error, "authorization_pending", StringComparison.Ordinal))
            {
                continue;
            }
            if (string.Equals(tok?.Error, "slow_down", StringComparison.Ordinal))
            {
                intervalSec += 5;
                continue;
            }

            throw new InvalidOperationException($"Google OAuth device flow failed: {tok?.Error} ({tok?.ErrorDescription})");
        }

        throw new TimeoutException("Google OAuth device authorization timed out.");
    }

    private static CachedGoogleToken? TryLoadCachedToken(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize(json, GoogleDriveJsonContext.Default.CachedGoogleToken);
        }
        catch
        {
            return null;
        }
    }

    private static void SaveCachedToken(string path, CachedGoogleToken token)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(token, GoogleDriveJsonContext.Default.CachedGoogleToken);
            File.WriteAllText(path, json);
        }
        catch
        {
            // Best-effort token cache save
        }
    }

    private static string EscapeDriveQuery(string s) => s.Replace("\\", "\\\\").Replace("'", "\\'");

    private static string SanitizeFileName(string name)
    {
        string clean = name.Trim().Replace('/', '_').Replace('\\', '_');
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            if (clean.IndexOf(c) >= 0) clean = clean.Replace(c, '_');
        }
        return string.IsNullOrWhiteSpace(clean) ? "unnamed" : clean;
    }

    private static string MakeUniquePath(string relPath, string fileId, HashSet<string> used)
    {
        if (used.Add(relPath)) return relPath;
        string ext = Path.GetExtension(relPath);
        string stem = ext.Length > 0 ? relPath[..^ext.Length] : relPath;
        string suffix = fileId.Length > 6 ? fileId[..6] : fileId;
        string candidate = $"{stem}_{suffix}{ext}";
        int n = 2;
        while (!used.Add(candidate))
        {
            candidate = $"{stem}_{suffix}_{n++}{ext}";
        }
        return candidate;
    }

    private static string ComputeDeterministicIdentityHex(string fileId, long size, string? md5)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"gdrive:{fileId}:{size}:{md5 ?? string.Empty}"));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
