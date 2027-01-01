using System.Text;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

/// <summary>Runs only when HYDRANT_TEST_S3 names a server, as the Sync workflow does.</summary>
internal sealed class RealS3FactAttribute : FactAttribute
{
    public RealS3FactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HYDRANT_TEST_S3")))
        {
            Skip = "Set HYDRANT_TEST_S3, HYDRANT_TEST_BUCKET, AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY to run this against a server.";
        }
    }
}

internal static class RealS3
{
    public static string Endpoint => Environment.GetEnvironmentVariable("HYDRANT_TEST_S3")!;

    public static string Bucket => Environment.GetEnvironmentVariable("HYDRANT_TEST_BUCKET") ?? "hydrant-test";

    public static S3MutableStore Open(string prefix) => S3MutableStore.Create(
        new Uri(Endpoint), Bucket, prefix, "us-east-1",
        Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID")!, Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY")!);
}

/// <summary>
/// Every conditional request sync relies on, sent to a real server. Each one must be refused and must leave the
/// object as it was. All are checked before failing, so one run lists everything a server lacks.
/// </summary>
public sealed class RealS3Tests
{
    [RealS3Fact]
    public async Task ServerHonoursEveryConditionalRequestSyncUses()
    {
        using S3MutableStore s3 = RealS3.Open("conditional-" + Guid.NewGuid().ToString("N") + "/");
        var wrong = new List<string>();
        var big = new byte[S3MutableStore.SinglePutThreshold + 1];

        RemoteVersion v1 = await Put(s3, "a", B("one"), Precondition.IfAbsent);
        RemoteVersion v2 = await Put(s3, "a", B("two"), Precondition.IfMatch(v1));
        RemoteVersion b = await Put(s3, "b", B("bee"), Precondition.IfAbsent);

        async Task Refused(string what, Func<Task> send, string path, string content)
        {
            string how = "accepted";
            try { await send(); }
            catch (PreconditionFailedException) { how = ""; }
            // AWS answers 404 instead of 412 when If-Match names an object that no longer exists.
            catch (CloudStoreException ex) when (content == "(none)" && ex.Message.Contains(" 404 ", StringComparison.Ordinal)) { how = ""; }
            catch (Exception ex) { how = ex.Message; }
            string now = await Read(s3, path);
            if (how.Length > 0 || now != content)
            {
                wrong.Add($"{what}: {(how.Length > 0 ? how : "refused")}, '{path}' is now '{now}'");
            }
        }

        await Refused("PutObject If-None-Match: *", () => Put(s3, "a", B("bad"), Precondition.IfAbsent), "a", "two");
        await Refused("PutObject stale If-Match", () => Put(s3, "a", B("bad"), Precondition.IfMatch(v1)), "a", "two");
        await Refused("PutObject If-Match, object gone", () => Put(s3, "gone", B("bad"), Precondition.IfMatch(v1)), "gone", "(none)");
        await Refused("CompleteMultipartUpload If-None-Match: *", () => Put(s3, "a", big, Precondition.IfAbsent), "a", "two");
        await Refused("CompleteMultipartUpload stale If-Match", () => Put(s3, "a", big, Precondition.IfMatch(v1)), "a", "two");
        await Refused("GetObject stale If-Match", () => s3.DownloadAsync("a", v1, new MemoryStream(), default), "a", "two");
        await Refused("CopyObject stale x-amz-copy-source-if-match", () => s3.RenameAsync("a", "c", Precondition.IfMatch(v1), default).AsTask(), "c", "(none)");
        await Refused("CopyObject If-None-Match: *", () => s3.RenameAsync("a", "b", Precondition.IfMatch(v2), default).AsTask(), "b", "bee");
        await Refused("DeleteObject stale If-Match", () => s3.DeleteAsync("b", Precondition.IfMatch(v1), default).AsTask(), "b", "bee");

        // The same requests with the right version must go through.
        if (await Read(s3, "a") == "two")
        {
            await s3.RenameAsync("a", "d", Precondition.IfMatch(v2), default);
            Assert.Equal(("(none)", "two"), (await Read(s3, "a"), await Read(s3, "d")));
        }
        if (await Read(s3, "b") == "bee")
        {
            await s3.DeleteAsync("b", Precondition.IfMatch(b), default);
            Assert.Equal("(none)", await Read(s3, "b"));
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    private static async Task<RemoteVersion> Put(S3MutableStore s3, string path, byte[] data, Precondition pre)
    {
        await using IUploadSession up = await s3.BeginUploadAsync(path, data.Length, pre, default);
        try
        {
            int n = 1;
            foreach (byte[] part in data.Chunk((int)S3MutableStore.SinglePutThreshold))
            {
                await up.PutPartAsync(n++, part, default);
            }
            return await up.CommitAsync(default);
        }
        catch
        {
            await up.AbortAsync(default);
            throw;
        }
    }

    private static async Task<string> Read(S3MutableStore s3, string path)
    {
        if (await s3.StatAsync(path, default) is not { } v)
        {
            return "(none)";
        }
        var ms = new MemoryStream();
        await s3.DownloadAsync(path, v, ms, default);
        return ms.Length > 100 ? $"({ms.Length} bytes)" : Encoding.UTF8.GetString(ms.ToArray());
    }
}
