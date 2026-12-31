using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class S3MutableStoreTests
{
    private static readonly Uri Endpoint = new("https://s3.example.invalid/");

    private static (S3MutableStore Store, FakeS3Handler S3) Create(string prefix = "data/")
    {
        var s3 = new FakeS3Handler("bucket");
        var store = S3MutableStore.Create(Endpoint, "bucket", prefix, "us-east-1", "AKIDEXAMPLE", "secret", innerHandler: s3);
        return (store, s3);
    }

    private static byte[] Bytes(int n, int seed)
    {
        byte[] b = new byte[n];
        new Random(seed).NextBytes(b);
        return b;
    }

    private static async Task<RemoteVersion> Upload(S3MutableStore store, string path, byte[] data, Precondition p, int partSize = 5 * 1024 * 1024)
    {
        await using IUploadSession up = await store.BeginUploadAsync(path, data.Length, p, default);
        int part = 1;
        int off = 0;
        do
        {
            int len = Math.Min(partSize, data.Length - off);
            await up.PutPartAsync(part++, data.AsMemory(off, len), default);
            off += len;
        }
        while (off < data.Length);
        return await up.CommitAsync(default);
    }

    [Fact]
    public async Task SmallObjectGoesUpInOneSignedPut()
    {
        var (store, s3) = Create();
        byte[] data = Bytes(1000, 1);
        RemoteVersion v = await Upload(store, "dir/small.bin", data, Precondition.IfAbsent);
        Assert.Equal(data, s3.Get("data/dir/small.bin"));
        Assert.Equal(s3.ETagOf("data/dir/small.bin"), v.Value);
        Assert.Equal(1000, v.Size);
        Assert.Equal(0, s3.PartRequests);
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/", s3.LastAuthorization);
        Assert.Equal(v, await store.StatAsync("dir/small.bin", default));
        Assert.Null(await store.StatAsync("missing.bin", default));
    }

    [Fact]
    public async Task LargeObjectUsesMultipartAndCompletes()
    {
        var (store, s3) = Create();
        byte[] data = Bytes(12 * 1024 * 1024 + 123, 2);
        RemoteVersion v = await Upload(store, "big.bin", data, Precondition.IfAbsent);
        Assert.Equal(data, s3.Get("data/big.bin"));
        Assert.Equal(3, s3.PartRequests);
        Assert.Equal(data.Length, v.Size);
        Assert.EndsWith("-3\"", v.Value);
        Assert.Equal(0, s3.OpenUploads);
    }

    [Fact]
    public async Task PreconditionsRefuseOverwritesOfUnseenVersions()
    {
        var (store, s3) = Create();
        RemoteVersion v1 = await Upload(store, "f.bin", Bytes(100, 3), Precondition.IfAbsent);

        // Creating again over an existing object is refused.
        var exists = await Assert.ThrowsAsync<PreconditionFailedException>(() => Upload(store, "f.bin", Bytes(100, 4), Precondition.IfAbsent));
        Assert.Equal(v1, exists.Actual);

        // Someone else changes it; our update based on v1 is refused, and their bytes stay.
        s3.Put("data/f.bin", Bytes(50, 5));
        await Assert.ThrowsAsync<PreconditionFailedException>(() => Upload(store, "f.bin", Bytes(100, 6), Precondition.IfMatch(v1)));
        Assert.Equal(Bytes(50, 5), s3.Get("data/f.bin"));

        // An update based on the current version succeeds, multipart too.
        RemoteVersion current = (await store.StatAsync("f.bin", default))!.Value;
        byte[] big = Bytes(11 * 1024 * 1024, 7);
        await Upload(store, "f.bin", big, Precondition.IfMatch(current));
        Assert.Equal(big, s3.Get("data/f.bin"));

        // A stale multipart completion is refused as well.
        await Assert.ThrowsAsync<PreconditionFailedException>(() => Upload(store, "f.bin", Bytes(11 * 1024 * 1024, 8), Precondition.IfMatch(current)));
        Assert.Equal(big, s3.Get("data/f.bin"));
    }

    [Fact]
    public async Task DeleteAndRenameNeedTheVersionTheyWereBasedOn()
    {
        var (store, s3) = Create();
        RemoteVersion v = await Upload(store, "a.bin", Bytes(10, 9), Precondition.IfAbsent);
        await Assert.ThrowsAsync<PreconditionFailedException>(async () =>
            await store.DeleteAsync("a.bin", Precondition.IfMatch(new RemoteVersion("\"stale\"", 10)), default));
        Assert.NotNull(s3.Get("data/a.bin"));

        await store.RenameAsync("a.bin", "b/renamed.bin", Precondition.IfMatch(v), default);
        Assert.Null(s3.Get("data/a.bin"));
        Assert.Equal(Bytes(10, 9), s3.Get("data/b/renamed.bin"));

        // Never rename on top of an existing object.
        await Upload(store, "c.bin", Bytes(5, 10), Precondition.IfAbsent);
        RemoteVersion vb = (await store.StatAsync("b/renamed.bin", default))!.Value;
        await Assert.ThrowsAsync<PreconditionFailedException>(async () => await store.RenameAsync("b/renamed.bin", "c.bin", Precondition.IfMatch(vb), default));
        Assert.Equal(Bytes(5, 10), s3.Get("data/c.bin"));

        await store.DeleteAsync("c.bin", Precondition.IfMatch((await store.StatAsync("c.bin", default))!.Value), default);
        Assert.Null(s3.Get("data/c.bin"));
        await store.DeleteAsync("c.bin", Precondition.Unconditional, default); // deleting what is gone is fine
    }

    [Fact]
    public async Task MultipartUploadResumesFromItsToken()
    {
        var (store, s3) = Create();
        byte[] data = Bytes(16 * 1024 * 1024, 11);
        const int part = 5 * 1024 * 1024;
        string token;
        await using (IUploadSession up = await store.BeginUploadAsync("resume.bin", data.Length, Precondition.IfAbsent, default))
        {
            await up.PutPartAsync(1, data.AsMemory(0, part), default);
            await up.PutPartAsync(2, data.AsMemory(part, part), default);
            token = up.ResumeToken;
        }
        Assert.Equal(2, s3.PartRequests);

        await using (IUploadSession resumed = await store.ResumeUploadAsync("resume.bin", token, default))
        {
            Assert.Equal(new[] { 1, 2 }, resumed.CompletedParts.Order().ToArray());
            await resumed.PutPartAsync(3, data.AsMemory(2 * part, part), default);
            await resumed.PutPartAsync(4, data.AsMemory(3 * part), default);
            RemoteVersion v = await resumed.CommitAsync(default);
            Assert.Equal(data.Length, v.Size);
        }
        Assert.Equal(4, s3.PartRequests);
        Assert.Equal(data, s3.Get("data/resume.bin"));
    }

    [Fact]
    public async Task AbortFreesTheUpload()
    {
        var (store, s3) = Create();
        await using IUploadSession up = await store.BeginUploadAsync("x.bin", 20 * 1024 * 1024, Precondition.IfAbsent, default);
        await up.PutPartAsync(1, Bytes(5 * 1024 * 1024, 12), default);
        Assert.Equal(1, s3.OpenUploads);
        await up.AbortAsync(default);
        Assert.Equal(0, s3.OpenUploads);
        Assert.Null(s3.Get("data/x.bin"));
    }

    [Fact]
    public async Task PreconditionProbeDetectsServersThatIgnoreThem()
    {
        var (store, s3) = Create();
        Assert.True(await store.VerifyPreconditionSupportAsync(default));
        Assert.Empty(s3.Keys);

        s3.IgnorePreconditions = true;
        Assert.False(await store.VerifyPreconditionSupportAsync(default));
        Assert.Empty(s3.Keys);
    }

    [Fact]
    public void ResumeTokenRoundTripsAndRejectsJunk()
    {
        var p = Precondition.IfMatch(new RemoteVersion("\"e1\"", 42));
        string token = S3MutableStore.BuildResumeToken("upload-1", p);
        Assert.True(S3MutableStore.TryParseResumeToken(token, out string id, out Precondition back));
        Assert.Equal("upload-1", id);
        Assert.Equal(p, back);
        Assert.False(S3MutableStore.TryParseResumeToken("s3-mpu:!!!", out _, out _));
        Assert.False(S3MutableStore.TryParseResumeToken("other", out _, out _));
    }
}
