using System.Runtime.Versioning;
using Hydrant.Core;
using Hydrant.Interop;

namespace Hydrant.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 0;
        }

        string cmd = args[0].ToLowerInvariant();
        if (cmd is "--dump-abi" or "dump-abi")
        {
            foreach (string line in CfAbi.DumpAbiLayout())
            {
                Console.WriteLine(line);
            }
            return 0;
        }

        if (cmd is "version" or "--version" or "-v")
        {
            Console.WriteLine("hydrant 0.1.0 (.NET 11 NativeAOT Cloud Files API provider)");
            return 0;
        }

        if (cmd == "init-store")
        {
            return RunInitStore(args[1..]);
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
        {
            Console.Error.WriteLine($"Command '{cmd}' requires Windows 10 1709 / Windows 11 with cldflt.sys.");
            return 1;
        }

        return cmd switch
        {
            "mount" => RunMount(args[1..]),
            "unmount" => RunUnmount(args[1..]),
            _ => Unknown(cmd),
        };
    }

    private static int Unknown(string cmd)
    {
        Console.Error.WriteLine($"Unknown command: {cmd}");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("hydrant 0.1.0 - NativeAOT .NET 11 Cloud Files API placeholder provider");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  hydrant --dump-abi");
        Console.WriteLine("  hydrant init-store <storePath> [--small-files N] [--large-file-mb N] [--torture-files N] [--seed N]");
        Console.WriteLine("  hydrant mount <storePath> <syncRootPath> [--policy partial|progressive|full] [--hydrate-mode range|whole-file]");
        Console.WriteLine("  hydrant unmount <syncRootPath>");
    }

    private static int RunInitStore(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: hydrant init-store <storePath> [--small-files N] [--large-file-mb N] [--torture-files N] [--seed N]");
            return 1;
        }

        string storePath = args[0];
        int smallFiles = GetIntOption(args, "--small-files", 10_000);
        int largeMb = GetIntOption(args, "--large-file-mb", 2048);
        int tortureFiles = GetIntOption(args, "--torture-files", 16);
        int seed = GetIntOption(args, "--seed", 42);

        var store = new ContentAddressedStore(storePath);
        var manifest = store.InitializeSyntheticStore(new InitStoreOptions(
            SmallFileCount: smallFiles,
            LargeFileMb: largeMb,
            TortureFileCount: tortureFiles,
            Seed: seed));
        Console.WriteLine($"Initialized CAS store at '{store.RootPath}' with {manifest.Files.Count} files.");
        return 0;
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunMount(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: hydrant mount <storePath> <syncRootPath> [--policy partial|progressive|full] [--hydrate-mode range|whole-file]");
            return 1;
        }

        string storePath = args[0];
        string syncRoot = args[1];
        string policyStr = GetStringOption(args, "--policy", "partial");
        string modeStr = GetStringOption(args, "--hydrate-mode", "range");

        var policy = policyStr.ToLowerInvariant() switch
        {
            "partial" => CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_PARTIAL,
            "progressive" => CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_PROGRESSIVE,
            "full" => CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL,
            _ => throw new ArgumentException($"Unknown policy: {policyStr}"),
        };
        var mode = modeStr.ToLowerInvariant() switch
        {
            "whole-file" => HydrateMode.WholeFile,
            _ => HydrateMode.Range,
        };

        int latencyMs = GetIntOption(args, "--latency-ms", 0);
        int jitterMs = GetIntOption(args, "--jitter-ms", 0);
        double failRate = GetDoubleOption(args, "--fail-rate", 0.0);
        int workers = GetIntOption(args, "--workers", 16);

        var store = new ContentAddressedStore(storePath);
        IBlobStore backend = (latencyMs > 0 || jitterMs > 0 || failRate > 0.0)
            ? new FaultInjectingStore(store, new FaultInjectionOptions(latencyMs, jitterMs, failRate))
            : store;
        var manifest = store.LoadManifest();
        var trace = new HydrationTraceLog(Console.WriteLine);

        using var provider = new CfSyncProvider(syncRoot, store, backend, trace, mode, policy, workers);
        provider.RegisterAndPopulate(manifest);
        provider.Connect();

        using var exitEvent = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            exitEvent.Set();
        };

        Console.WriteLine("Hydrant connected. Press Ctrl+C to disconnect cleanly.");
        exitEvent.Wait();
        Console.WriteLine($"Disconnecting. requested={trace.TotalRequestedBytes}B transferred={trace.TotalTransferredBytes}B skipped={trace.TotalCancelledBytesSkipped}B failures={trace.TotalFailures}");
        return 0;
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunUnmount(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: hydrant unmount <syncRootPath>");
            return 1;
        }

        CfSyncProvider.Unregister(args[0]);
        Console.WriteLine($"Unregistered sync root '{Path.GetFullPath(args[0])}'.");
        return 0;
    }

    internal static int GetIntOption(string[] args, string name, int defaultValue)
    {
        string? raw = FindOptionValue(args, name);
        return raw is not null && int.TryParse(raw, out int parsed) ? parsed : defaultValue;
    }

    internal static double GetDoubleOption(string[] args, string name, double defaultValue)
    {
        string? raw = FindOptionValue(args, name);
        return raw is not null && double.TryParse(
            raw,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double parsed) ? parsed : defaultValue;
    }

    internal static string GetStringOption(string[] args, string name, string defaultValue)
        => FindOptionValue(args, name) ?? defaultValue;

    internal static string? FindOptionValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return null;
    }
}
