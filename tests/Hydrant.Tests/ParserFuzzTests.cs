using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

/// <summary>
/// Mutation fuzzing for every parser that reads untrusted or on-disk bytes. Each target starts from valid input and
/// applies seeded random mutations (bit flips, random bytes, truncation, duplication, insertion, runs of 0x00/0xFF).
/// A parser passes when it either succeeds or throws one of the exception types it documents, and never takes longer
/// than a second on one input. A failure prints the seed and iteration so it can be replayed exactly.
/// </summary>
public sealed class ParserFuzzTests
{
    private const int Iterations = 1500;
    private static readonly TimeSpan PerInputLimit = TimeSpan.FromSeconds(1);

    internal static byte[] Mutate(byte[] seed, Random rng)
    {
        var data = new List<byte>(seed);
        int ops = 1 + rng.Next(4);
        for (int i = 0; i < ops; i++)
        {
            switch (rng.Next(7))
            {
                case 0 when data.Count > 0:
                    int bit = rng.Next(data.Count * 8);
                    data[bit / 8] ^= (byte)(1 << (bit % 8));
                    break;
                case 1 when data.Count > 0:
                    data[rng.Next(data.Count)] = (byte)rng.Next(256);
                    break;
                case 2 when data.Count > 0:
                    int cut = rng.Next(data.Count + 1);
                    data.RemoveRange(cut, data.Count - cut);
                    break;
                case 3 when data.Count > 0:
                    int from = rng.Next(data.Count);
                    int len = Math.Min(rng.Next(1, 64), data.Count - from);
                    data.InsertRange(rng.Next(data.Count + 1), data.GetRange(from, len));
                    break;
                case 4:
                    byte[] junk = new byte[rng.Next(1, 32)];
                    rng.NextBytes(junk);
                    data.InsertRange(rng.Next(data.Count + 1), junk);
                    break;
                case 5 when data.Count > 0:
                    int at = rng.Next(data.Count);
                    byte fill = rng.Next(2) == 0 ? (byte)0x00 : (byte)0xFF;
                    for (int k = at; k < Math.Min(data.Count, at + rng.Next(1, 9)); k++)
                    {
                        data[k] = fill;
                    }
                    break;
                default:
                    if (data.Count > 0)
                    {
                        data[rng.Next(data.Count)] ^= 0x80;
                    }
                    break;
            }
        }
        return [.. data];
    }

    private static void Fuzz(string name, byte[] seed, int seedNumber, Action<byte[]> parse, params Type[] allowed)
    {
        parse(seed); // the unmutated seed must always parse
        var rng = new Random(seedNumber);
        for (int i = 0; i < Iterations; i++)
        {
            byte[] input = Mutate(seed, rng);
            var sw = Stopwatch.StartNew();
            try
            {
                parse(input);
            }
            catch (Exception ex) when (allowed.Any(t => t.IsInstanceOfType(ex)))
            {
            }
            catch (Exception ex)
            {
                Assert.Fail($"{name}: seed {seedNumber}, iteration {i}: {ex.GetType().Name}: {ex.Message}\n" +
                            $"input ({input.Length} B): {Convert.ToHexString(input.AsSpan(0, Math.Min(input.Length, 256)))}");
            }
            Assert.True(sw.Elapsed < PerInputLimit, $"{name}: seed {seedNumber}, iteration {i} took {sw.Elapsed.TotalMilliseconds:F0} ms");
        }
    }

    [Fact]
    public void ZipCentralDirectory()
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (string n in new[] { "a.txt", "dir/b.bin", "dir/sub/c.json" })
            {
                using Stream s = zip.CreateEntry(n, CompressionLevel.Fastest).Open();
                s.Write(Encoding.UTF8.GetBytes(n + new string('x', 300)));
            }
        }
        byte[] archive = ms.ToArray();
        int eocd = RemoteZipBlobStore.FindEocdOffset(archive);
        uint cdSize = BitConverter.ToUInt32(archive, eocd + 12);
        uint cdOffset = BitConverter.ToUInt32(archive, eocd + 16);
        byte[] cd = archive.AsSpan((int)cdOffset, (int)cdSize).ToArray();
        var url = new Uri("https://example.invalid/a.zip");

        Fuzz("zip-cd", cd, 1001, b =>
        {
            foreach (RemoteZipEntryInfo e in RemoteZipBlobStore.ParseCentralDirectory(url, b))
            {
                Assert.True(e.CompressedSize >= 0 && e.UncompressedSize >= 0 && e.LocalHeaderOffset >= 0, $"negative size or offset for {e.RelativePath}");
            }
        },
            typeof(InvalidDataException), typeof(CloudStoreException));
        Fuzz("zip-eocd", archive[^200..], 1002, b => RemoteZipBlobStore.FindEocdOffset(b));
    }

    [Fact]
    public async Task TarHeaders()
    {
        var ms = new MemoryStream();
        using (var writer = new TarWriter(ms, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (string n in new[] { "a.txt", "dir/b.bin" })
            {
                var e = new UstarTarEntry(TarEntryType.RegularFile, n) { DataStream = new MemoryStream(new byte[700]) };
                writer.WriteEntry(e);
            }
        }
        byte[] tar = ms.ToArray();

        // ScanTarAsync is async; drive it synchronously over an in-memory source.
        Fuzz("tar", tar, 2001, b =>
        {
            using var src = new MemoryRangeSource(b);
            RemoteFormatInspector.ScanTarAsync(src, "fuzz").GetAwaiter().GetResult();
        }, typeof(InvalidDataException));
        await Task.CompletedTask;
    }

    [Fact]
    public void S3ListXml()
    {
        byte[] xml = Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">" +
            "<Name>bucket</Name><Prefix>data/</Prefix><IsTruncated>true</IsTruncated><NextContinuationToken>tok</NextContinuationToken>" +
            "<Contents><Key>data/a.bin</Key><Size>1024</Size><ETag>\"abc\"</ETag></Contents>" +
            "<Contents><Key>data/dir/b.bin</Key><Size>7</Size><ETag>\"def\"</ETag></Contents></ListBucketResult>");
        var endpoint = new Uri("https://s3.example.invalid/");
        Fuzz("s3-xml", xml, 3001, b =>
        {
            var entries = new List<RemoteHttpResolvedEntry>();
            S3Mount.ParseListPage(new MemoryStream(b), "bucket", "data/", endpoint, entries);
            Assert.All(entries, e => Assert.True(e.Size >= 0));
        }, typeof(XmlException), typeof(InvalidDataException), typeof(FormatException));
    }

    [Fact]
    public void ChunkManifestBytes()
    {
        byte[] data = new byte[400_000];
        new Random(4).NextBytes(data);
        byte[] seed = ChunkManifest.Build(data, FastCdcGearChunker.Default).Serialize();
        Fuzz("chunk-manifest", seed, 4001, b => ChunkManifest.Deserialize(b), typeof(InvalidDataException));
    }

    [Fact]
    public void UsnReadBuffer()
    {
        byte[] seed = UsnJournalTests.Buffer(99,
            UsnJournalTests.V2(1, 2, 3, UsnReason.Close | UsnReason.DataExtend, "a.txt"),
            UsnJournalTests.V3(2, 5, 6, UsnReason.RenameOldName, "b.txt"),
            UsnJournalTests.V2(3, 2, 3, UsnReason.Close | UsnReason.FileDelete, "c.txt"));
        var mapper = new UsnChangeMapper(p => p == 3UL ? string.Empty : null);
        Fuzz("usn", seed, 5001, b =>
        {
            var records = new List<UsnRecord>();
            UsnRecordParser.Parse(b, records);
            var changes = new List<HostChange>();
            foreach (UsnRecord r in records)
            {
                mapper.Map(r, changes);
            }
        }, typeof(InvalidDataException));
    }

    [Fact]
    public async Task SyncJournalFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "hydrant-fuzz-journal-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (FileSyncJournal j = FileSyncJournal.Open(dir))
            {
                for (int i = 0; i < 6; i++)
                {
                    await j.AppendAsync(new JournalRecord(0, (JournalRecordKind)(1 + i % 9), $"p/{i}.bin", i % 2 == 0 ? "q.bin" : null,
                        new RemoteVersion("\"e\"", i), i % 3 == 0 ? "d" : null, i), default);
                }
            }
            string log = Path.Combine(dir, FileSyncJournal.LogFileName);
            byte[] seed = File.ReadAllBytes(log);

            // The time limit is for the parser, so the fuzzed images are parsed in memory. Opening each one from disk
            // also timed the flush that cuts a torn tail, which on a busy Windows runner can take over a second.
            Fuzz("sync-journal", seed, 6001, b =>
            {
                List<JournalRecord> records = FileSyncJournal.ParseLog(new MemoryStream(b, writable: false));
                Assert.True(records.Count <= 6);
            }, typeof(InvalidDataException));

            // A few damaged images still go through Open from disk, untimed, to check that recovery opens them.
            var rng = new Random(6002);
            for (int i = 0; i < 25; i++)
            {
                byte[] damaged = Mutate(seed, rng);
                File.WriteAllBytes(log, damaged);
                FileSyncJournal j;
                try
                {
                    j = FileSyncJournal.Open(dir);
                }
                catch (InvalidDataException)
                {
                    continue;
                }
                try
                {
                    long count = 0;
                    var e = j.ReplayAsync(0, default).GetAsyncEnumerator();
                    while (e.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                    {
                        count++;
                    }
                    Assert.True(count <= 6);
                    if (damaged.Length > 0) // an empty file is a new journal, with no header to parse
                    {
                        Assert.Equal(FileSyncJournal.ParseLog(new MemoryStream(damaged, writable: false)).Count, count);
                    }
                }
                finally
                {
                    j.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FileIdentityBlobs()
    {
        byte[] sha = new byte[32];
        new Random(7).NextBytes(sha);
        Fuzz("file-identity", FileIdentityCodec.Encode(123_456, sha), 7001, b => FileIdentityCodec.TryDecode(b, out _));
        Fuzz("dir-identity", LazyTreeIndex.EncodeDirectoryIdentity("models/sub"), 7002, b => LazyTreeIndex.TryDecodeDirectoryIdentity(b, out _));
    }

    [Fact]
    public void PqKeyFileFields()
    {
        byte[] seed = PqKeyFile.Write("HPQK", 1, new byte[40], new byte[12], [1, 2, 3]);
        Fuzz("pq-keyfile", seed, 8001, b => PqKeyFile.Read(b, "HPQK"u8, 3), typeof(InvalidDataException));
    }

    [Fact]
    public void ControlPlaneJson()
    {
        using var server = new ControlPlaneServer(new NullHandler(), "hydrant-fuzz-" + Guid.NewGuid().ToString("N")[..12]);
        byte[] seed = Encoding.UTF8.GetBytes("{\"action\":\"mount-remove\",\"syncRoot\":\"C:\\\\x\",\"unregister\":true,\"args\":[\"mount-http\",\"u\",\"r\"]}");
        Fuzz("control-json", seed, 9001, b => server.DispatchLine(Encoding.UTF8.GetString(b)));
    }

    private sealed class NullHandler : IControlPlaneHandler
    {
        public DaemonStatusDto GetStatus() => new();
        public ControlActionDto AddMount(string[] commandAndArgs) => new() { Ok = true, Action = "mount-add" };
        public ControlActionDto RemoveMount(string syncRoot, bool unregister) => new() { Ok = true, Action = "mount-remove" };
        public ControlActionDto DehydrateAll() => new() { Ok = true, Action = "dehydrate-all" };
        public ControlActionDto RequestStop() => new() { Ok = true, Action = "stop" };
    }

    private sealed class MemoryRangeSource(byte[] data) : IRangeSource
    {
        public long Length => data.Length;

        public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            if (offset >= data.Length)
            {
                return ValueTask.FromResult(0);
            }
            int n = (int)Math.Min(destination.Length, data.Length - offset);
            data.AsSpan((int)offset, n).CopyTo(destination.Span);
            return ValueTask.FromResult(n);
        }

        public void Dispose()
        {
        }
    }
}
