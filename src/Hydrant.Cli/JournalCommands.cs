using System.Diagnostics;
using Hydrant.Core;

namespace Hydrant.Cli;

/// <summary>
/// <c>hydrant journal</c> prints a sync journal; <c>hydrant journal-crash-test</c> kills a writer process at random
/// points and checks that every append it acknowledged survived.
/// </summary>
internal static class JournalCommands
{
    public static int Dump(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: hydrant journal <dir> [--from LSN]");
            return 1;
        }
        long from = args.Length >= 3 && args[1] == "--from" ? long.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 0;
        FileSyncJournal journal = FileSyncJournal.Open(args[0]);
        try
        {
            Console.WriteLine($"# next LSN {journal.NextLsn}, checkpoint {journal.CheckpointLsn}, torn bytes cut {journal.RecoveredTornBytes}");
            var e = journal.ReplayAsync(from, default).GetAsyncEnumerator();
            while (e.MoveNextAsync().AsTask().GetAwaiter().GetResult())
            {
                JournalRecord r = e.Current;
                string when = r.TimestampUtcTicks > 0 ? new DateTime(r.TimestampUtcTicks, DateTimeKind.Utc).ToString("O") : "-";
                Console.WriteLine($"{r.Lsn}\t{when}\t{r.Kind}\t{r.Path}{(r.OtherPath is null ? "" : " -> " + r.OtherPath)}\t{r.Detail}");
            }
            return 0;
        }
        finally
        {
            journal.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>Child mode: append records forever, printing each LSN only after AppendAsync returns.</summary>
    public static int CrashChild(string[] args)
    {
        string dir = args[0];
        int writers = args.Length > 1 ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 4;
        FileSyncJournal journal = FileSyncJournal.Open(dir);
        var outLock = new object();
        var tasks = Enumerable.Range(0, writers).Select(w => Task.Run(async () =>
        {
            for (long i = 0; ; i++)
            {
                long lsn = await journal.AppendAsync(
                    new JournalRecord(0, JournalRecordKind.Write, $"w{w}/file-{i}.bin", null, RemoteVersion.None, new string('x', (int)(i % 97)), DateTime.UtcNow.Ticks),
                    CancellationToken.None).ConfigureAwait(false);
                lock (outLock)
                {
                    Console.Out.WriteLine($"ACK {lsn}");
                    Console.Out.Flush();
                }
            }
        })).ToArray();
        Task.WaitAll(tasks);
        return 0;
    }

    public static int CrashTest(string[] args)
    {
        int rounds = 25;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--rounds")
            {
                rounds = int.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot find this executable's path.");
        string dir = Path.Combine(Path.GetTempPath(), "hydrant-journal-crash-" + Guid.NewGuid().ToString("N"));
        var rng = new Random(20261230);
        long totalAcked = 0;
        int failures = 0;
        try
        {
            for (int round = 1; round <= rounds; round++)
            {
                long before = CountRecords(dir, out _);
                var psi = new ProcessStartInfo(exe)
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                };
                psi.ArgumentList.Add("journal-crash-child");
                psi.ArgumentList.Add(dir);
                psi.ArgumentList.Add("4");
                using Process child = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the writer.");

                long maxAcked = 0;
                int acks = 0;
                int killAfter = rng.Next(1, 400);
                string? line;
                while ((line = child.StandardOutput.ReadLine()) is not null)
                {
                    if (line.StartsWith("ACK ", StringComparison.Ordinal))
                    {
                        maxAcked = Math.Max(maxAcked, long.Parse(line.AsSpan(4), System.Globalization.CultureInfo.InvariantCulture));
                        if (++acks >= killAfter)
                        {
                            child.Kill(entireProcessTree: true);
                            break;
                        }
                    }
                }
                child.WaitForExit();
                totalAcked += acks;

                long after = CountRecords(dir, out long lastLsn);
                bool ok = lastLsn >= maxAcked && after - before >= acks;
                Console.WriteLine($"round {round}: killed after {acks} acknowledged appends (highest LSN {maxAcked}); journal holds {after} records up to LSN {lastLsn} -> {(ok ? "OK" : "LOST")}");
                if (!ok)
                {
                    failures++;
                }
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
        Console.WriteLine(failures == 0
            ? $"PASS: {rounds} kills, {totalAcked} acknowledged appends, none lost."
            : $"FAIL: {failures} of {rounds} rounds lost acknowledged appends.");
        return failures == 0 ? 0 : 1;
    }

    private static long CountRecords(string dir, out long lastLsn)
    {
        lastLsn = 0;
        if (!Directory.Exists(dir))
        {
            return 0;
        }
        FileSyncJournal journal = FileSyncJournal.Open(dir);
        try
        {
            long n = 0;
            long prev = 0;
            var e = journal.ReplayAsync(0, default).GetAsyncEnumerator();
            while (e.MoveNextAsync().AsTask().GetAwaiter().GetResult())
            {
                if (e.Current.Lsn <= prev)
                {
                    throw new InvalidDataException($"LSN {e.Current.Lsn} follows {prev}.");
                }
                prev = e.Current.Lsn;
                n++;
            }
            lastLsn = prev;
            return n;
        }
        finally
        {
            journal.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
