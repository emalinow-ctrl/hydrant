using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Hydrant.Core;
using Hydrant.Interop;

namespace Hydrant.Cli;

[SupportedOSPlatform("windows10.0.16299")]
internal static class TortureHarness
{
    public static int Run(
        string syncRootPath,
        string storePath,
        int readers,
        double cancelRate,
        int rounds,
        int seed,
        bool dehydrateBetweenRounds,
        int opsPerReader = 24)
    {
        string root = Path.GetFullPath(syncRootPath);
        var store = new ContentAddressedStore(storePath);
        StoreManifest manifest = store.LoadManifest();

        var targets = manifest.Files
            .Where(f => f.RelativePath.StartsWith("torture/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (targets.Count == 0)
        {
            targets = manifest.Files.Where(f => f.Size <= 16L * 1024 * 1024).Take(32).ToList();
        }
        if (targets.Count == 0)
        {
            Console.Error.WriteLine("No target files found in store manifest.");
            return 1;
        }

        Console.WriteLine($"Torture harness: root='{root}' files={targets.Count} readers={readers} cancelRate={cancelRate:P0} rounds={rounds} seed={seed} opsPerReader={opsPerReader}");

        long totalReads = 0;
        long totalCancelsIssued = 0;
        long totalAborted = 0;
        long totalIoErrors = 0;
        var errorCounts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var sw = Stopwatch.StartNew();

        for (int round = 1; round <= rounds; round++)
        {
            var tasks = new Task[readers];
            for (int r = 0; r < readers; r++)
            {
                int readerId = r;
                int roundIndex = round;
                tasks[r] = Task.Run(() =>
                {
                    var rng = new Random(seed ^ (roundIndex * 7919) ^ (readerId * 104729));
                    byte[] buffer = new byte[128 * 1024];

                    for (int op = 0; op < opsPerReader; op++)
                    {
                        var entry = targets[rng.Next(targets.Count)];
                        if (entry.Size == 0)
                        {
                            continue;
                        }

                        string fullPath = Path.Combine(root, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                        long offset = rng.NextInt64(0, entry.Size);
                        int maxLen = (int)Math.Min(buffer.Length, entry.Size - offset);
                        int len = Math.Max(1, rng.Next(1, maxLen + 1));
                        // Deliberately skew off 4 KB boundaries when possible.
                        if (offset % 4096 == 0 && offset + 13 < entry.Size && len > 13)
                        {
                            offset += 13;
                            len -= 13;
                        }

                        bool shouldCancel = rng.NextDouble() < cancelRate;
                        bool closeEarly = shouldCancel && rng.NextDouble() < 0.25;

                        var outcome = ExecuteOverlappedRead(fullPath, offset, buffer.AsSpan(0, len), shouldCancel, closeEarly);
                        Interlocked.Increment(ref totalReads);
                        if (outcome.CancelIssued) Interlocked.Increment(ref totalCancelsIssued);
                        if (outcome.Aborted) Interlocked.Increment(ref totalAborted);
                        if (outcome.UnexpectedError)
                        {
                            long errNum = Interlocked.Increment(ref totalIoErrors);
                            errorCounts.AddOrUpdate($"{outcome.ErrorWhere} Win32 error {outcome.ErrorCode}", 1, (_, n) => n + 1);
                            if (errNum <= 10)
                            {
                                Console.Error.WriteLine($"  ERR#{errNum}: {entry.RelativePath} size={entry.Size} off={offset} len={len} cancel={shouldCancel} where={outcome.ErrorWhere} code={outcome.ErrorCode}");
                            }
                        }
                    }
                });
            }

            Task.WaitAll(tasks);

            if (dehydrateBetweenRounds && round < rounds)
            {
                foreach (var entry in targets)
                {
                    if (entry.Size == 0) continue;
                    string fullPath = Path.Combine(root, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    PlaceholderInspector.Dehydrate(fullPath);
                }
            }

            Console.WriteLine($"Round {round}/{rounds} complete: reads={totalReads} cancels={totalCancelsIssued} aborted={totalAborted} unexpectedErrors={totalIoErrors}");
        }

        // Final verification sweep: exact SHA-256 and placeholder IN_SYNC check on every target file.
        int hashMismatches = 0;
        int stateErrors = 0;

        foreach (var entry in targets)
        {
            string fullPath = Path.Combine(root, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                string actualSha;
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    byte[] hash = SHA256.HashData(fs);
                    actualSha = Convert.ToHexStringLower(hash);
                }

                if (!string.Equals(actualSha, entry.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine($"SHA-256 MISMATCH: {entry.RelativePath} expected={entry.Sha256Hex} actual={actualSha}");
                    DescribeMismatch(store, entry, fullPath);
                    hashMismatches++;
                }

                var status = PlaceholderInspector.Inspect(fullPath);
                if (!status.HasStandardInfo)
                {
                    Console.Error.WriteLine($"STATE ERROR: {entry.RelativePath} lost placeholder metadata");
                    stateErrors++;
                }
                else if (status.StandardInfo.InSyncState != CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC ||
                         status.StandardInfo.ModifiedDataSize != 0)
                {
                    Console.Error.WriteLine(
                        $"STATE ERROR: {entry.RelativePath} inSync={status.StandardInfo.InSyncState} modified={status.StandardInfo.ModifiedDataSize}");
                    stateErrors++;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"VERIFY ERROR: {entry.RelativePath}: {ex.Message}");
                hashMismatches++;
            }
        }

        sw.Stop();
        foreach (var kv in errorCounts.OrderByDescending(kv => kv.Value))
        {
            Console.Error.WriteLine($"UNEXPECTED: {kv.Value} x {kv.Key}");
        }
        Console.WriteLine(
            $"Torture finished in {sw.Elapsed.TotalSeconds:F2}s: reads={totalReads} cancels={totalCancelsIssued} aborted={totalAborted} " +
            $"ioErrors={totalIoErrors} hashMismatches={hashMismatches} stateErrors={stateErrors}");

        return (totalIoErrors == 0 && hashMismatches == 0 && stateErrors == 0) ? 0 : 1;
    }

    /// <summary>Prints which 4 KB pages differ and what they hold, to tell zeros from shifted or foreign bytes.</summary>
    private static void DescribeMismatch(ContentAddressedStore store, StoreManifestEntry entry, string fullPath)
    {
        try
        {
            byte[] expected = store.ReadRangeAsync(entry.Sha256Hex, 0, (int)entry.Size, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            byte[] actual = File.ReadAllBytes(fullPath);
            Console.Error.WriteLine($"  sizes: expected={expected.Length} actual={actual.Length}");
            int pages = (Math.Max(expected.Length, actual.Length) + 4095) / 4096;
            int shown = 0;
            int bad = 0;
            for (int p = 0; p < pages; p++)
            {
                int start = p * 4096;
                int eLen = Math.Clamp(expected.Length - start, 0, 4096);
                int aLen = Math.Clamp(actual.Length - start, 0, 4096);
                var e = expected.AsSpan(start, eLen);
                var a = actual.AsSpan(start, aLen);
                if (e.SequenceEqual(a))
                {
                    continue;
                }
                bad++;
                if (shown++ >= 8)
                {
                    continue;
                }
                int firstDiff = 0;
                while (firstDiff < Math.Min(eLen, aLen) && e[firstDiff] == a[firstDiff]) firstDiff++;
                bool allZero = !a.ContainsAnyExcept((byte)0);
                int shift = FindShift(expected, a[firstDiff..]);
                Console.Error.WriteLine(
                    $"  page {p} (offset {start}): first diff at +{firstDiff}, actual all zeros={allZero}" +
                    (shift == int.MinValue ? ", not found elsewhere in the file" : $", actual bytes match expected at offset {shift}"));
            }
            Console.Error.WriteLine($"  {bad} of {pages} pages differ");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  could not describe mismatch: {ex.Message}");
        }
    }

    private static int FindShift(byte[] expected, ReadOnlySpan<byte> actualPage)
    {
        if (actualPage.Length < 64 || !actualPage.ContainsAnyExcept((byte)0))
        {
            return int.MinValue;
        }
        int idx = expected.AsSpan().IndexOf(actualPage[..64]);
        return idx < 0 ? int.MinValue : idx;
    }

    private readonly record struct ReadOutcome(bool CancelIssued, bool Aborted, bool UnexpectedError, string? ErrorWhere = null, int ErrorCode = 0);

    private static unsafe ReadOutcome ExecuteOverlappedRead(
        string fullPath,
        long offset,
        Span<byte> buffer,
        bool shouldCancel,
        bool closeEarly)
    {
        nint handle = Kernel32Native.CreateFileW(
            fullPath,
            Kernel32Native.GENERIC_READ,
            Kernel32Native.FILE_SHARE_READ | Kernel32Native.FILE_SHARE_WRITE | Kernel32Native.FILE_SHARE_DELETE,
            null,
            Kernel32Native.OPEN_EXISTING,
            Kernel32Native.FILE_FLAG_OVERLAPPED,
            0);

        if (handle == Kernel32Native.InvalidHandleValue)
        {
            return new ReadOutcome(false, false, true, "CreateFileW", Marshal.GetLastPInvokeError());
        }

        nint ev = Kernel32Native.CreateEventW(null, true, false, null);
        if (ev == 0)
        {
            Kernel32Native.CloseHandle(handle);
            return new ReadOutcome(false, false, true, "CreateEventW", Marshal.GetLastPInvokeError());
        }

        bool cancelIssued = false;
        bool aborted = false;
        bool unexpected = false;
        string? errorWhere = null;
        int errorCode = 0;
        bool handleClosed = false;

        try
        {
            var ov = new NATIVE_OVERLAPPED
            {
                OffsetLow = unchecked((uint)(offset & 0xFFFFFFFF)),
                OffsetHigh = unchecked((uint)((offset >> 32) & 0xFFFFFFFF)),
                EventHandle = ev,
            };

            fixed (byte* bufPtr = buffer)
            {
                bool ok = Kernel32Native.ReadFile(handle, bufPtr, (uint)buffer.Length, out _, &ov);
                int err = ok ? 0 : Marshal.GetLastPInvokeError();

                if (!ok && err == Kernel32Native.ERROR_IO_PENDING)
                {
                    if (shouldCancel)
                    {
                        cancelIssued = true;
                        if (closeEarly)
                        {
                            // Cancel all pending I/O on this handle, wait for IRP completion so stack &ov
                            // remains valid, then close immediately.
                            Kernel32Native.CancelIoEx(handle, null);
                            aborted = true;
                        }
                        else if (!Kernel32Native.CancelIoEx(handle, &ov))
                        {
                            int cancelErr = Marshal.GetLastPInvokeError();
                            if (cancelErr != Kernel32Native.ERROR_NOT_FOUND)
                            {
                                unexpected = true;
                                errorWhere = "CancelIoEx";
                                errorCode = cancelErr;
                            }
                        }
                    }

                    bool done = Kernel32Native.GetOverlappedResult(handle, &ov, out _, bWait: true);
                    if (!done)
                    {
                        int waitErr = Marshal.GetLastPInvokeError();
                        if (waitErr == Kernel32Native.ERROR_OPERATION_ABORTED)
                        {
                            aborted = true;
                        }
                        else
                        {
                            unexpected = true;
                            errorWhere = "GetOverlappedResult";
                            errorCode = waitErr;
                        }
                    }
                }
                else if (!ok)
                {
                    if (err == Kernel32Native.ERROR_OPERATION_ABORTED)
                    {
                        aborted = true;
                    }
                    else
                    {
                        unexpected = true;
                        errorWhere = "ReadFile";
                        errorCode = err;
                    }
                }
            }
        }
        finally
        {
            if (!handleClosed)
            {
                Kernel32Native.CloseHandle(handle);
            }
            Kernel32Native.CloseHandle(ev);
        }

        return new ReadOutcome(cancelIssued, aborted, unexpected, errorWhere, errorCode);
    }
}
