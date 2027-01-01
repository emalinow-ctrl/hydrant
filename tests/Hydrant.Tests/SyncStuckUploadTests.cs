using System.Net;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

/// <summary>An interrupted multipart upload that cannot be finished any more must start over, not fail in every round.</summary>
public sealed class SyncStuckUploadTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hydrant-stuck-").FullName;
    private readonly FakeS3Handler _s3 = new("bucket");
    private readonly Wire _wire;
    private readonly string _file;

    public SyncStuckUploadTests()
    {
        _wire = new Wire(_s3);
        _file = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "root")).FullName, "big.bin");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task AfterTheServerDroppedTheParts()
    {
        byte[] data = Write(1);
        await InterruptedRoundAsync();
        _wire.Expired = true;
        await EndsUpOnTheRemoteAsync(data);
    }

    [Fact]
    public async Task AfterAnotherDeviceDeletedTheObject()
    {
        Write(1);
        await RoundAsync();
        byte[] edited = Write(2);
        await InterruptedRoundAsync();
        using (var other = new HttpMessageInvoker(_s3, disposeHandler: false))
        {
            (await other.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "https://s3.example.invalid/bucket/big.bin"), default)).Dispose();
        }
        Assert.Null(_s3.Get("big.bin"));
        await EndsUpOnTheRemoteAsync(edited);
    }

    private byte[] Write(int seed)
    {
        byte[] data = new byte[11 * 1024 * 1024]; // three 5 MiB parts
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(_file, data);
        File.SetLastWriteTimeUtc(_file, new DateTime(2026, 12, 30, 0, seed, 0, DateTimeKind.Utc));
        return data;
    }

    private async Task InterruptedRoundAsync()
    {
        _s3.FailPartsAfter = _s3.PartRequests + 1;
        await RoundAsync();
        _s3.FailPartsAfter = int.MaxValue;
        Assert.Equal(1, _s3.OpenUploads);
    }

    private async Task EndsUpOnTheRemoteAsync(byte[] data)
    {
        string errors = "";
        for (int round = 1; round <= 3; round++)
        {
            errors += $"round {round}: {await RoundAsync()}\n";
        }
        Assert.True(_s3.Get("big.bin") is { } got && got.AsSpan().SequenceEqual(data), "The file never reached the remote.\n" + errors);
    }

    // Each round is a new process.
    private async Task<string> RoundAsync()
    {
        string journalDir = Path.Combine(_dir, "journal");
        await using var journal = FileSyncJournal.Open(journalDir);
        await journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RescanNeeded, "", null, RemoteVersion.None, "start", 0), default);
        var store = S3MutableStore.Create(new Uri("https://s3.example.invalid/"), "bucket", "", "us-east-1", "AKID", "secret", innerHandler: _wire);
        var engine = new SyncEngine(journal, store, store, SyncStateStore.Open(journalDir), Path.GetDirectoryName(_file)!,
            new UploadPipelineOptions { DeviceName = "A", PartSize = 5 * 1024 * 1024, MaxParallelParts = 1 });
        SyncRunResult r = await engine.RunOnceAsync(default);
        return string.Join("; ", r.Pull.Errors.Concat(r.Push.Errors));
    }

    private sealed class Wire(FakeS3Handler s3) : DelegatingHandler(s3)
    {
        private string? _upload;
        public bool Expired;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string query = request.RequestUri!.Query;
            int at = query.IndexOf("uploadId=", StringComparison.Ordinal);
            if (at >= 0)
            {
                string id = query[(at + 9)..].Split('&')[0];
                _upload ??= id;
                if (Expired && id == _upload) return NotFound();
            }
            HttpResponseMessage r = await base.SendAsync(request, cancellationToken);
            // As on AWS: If-Match on an object that is gone is a 404, not a 412.
            return r.StatusCode == HttpStatusCode.PreconditionFailed && request.Headers.Contains("If-Match") && s3.Get("big.bin") is null ? NotFound() : r;
        }

        private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound) { Content = new StringContent("") };
    }
}
