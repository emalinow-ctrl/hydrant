using System.Runtime.Versioning;
using Hydrant.Core;
using Hydrant.Interop;

namespace Hydrant.Cli;

internal static class Program
{
    public const string VersionString = "0.6.0";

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
            Console.WriteLine($"hydrant {VersionString} (.NET 11 NativeAOT Cloud Files API provider)");
            return 0;
        }

        if (cmd == "init-store")
        {
            return RunInitStore(args[1..]);
        }

        switch (cmd)
        {
            case "keygen-pq": return PqCommands.KeygenPq(args[1..]);
            case "pack-pq": return PqCommands.PackPq(args[1..]);
            case "sign":
            case "sign-manifest": return PqCommands.Sign(args[1..]);
            case "verify": return PqCommands.Verify(args[1..]);
            case "inspect-remote": return RunInspectRemote(args[1..]);
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
        {
            Console.Error.WriteLine($"Command '{cmd}' requires Windows 10 1709 / Windows 11 with cldflt.sys.");
            return 1;
        }

        return cmd switch
        {
            "mount" => RunMount(args[1..]),
            "mount-http" => RunMountHttp(args[1..]),
            "mount-hf" => RunMountHuggingFace(args[1..]),
            "mount-zip" => RunMountZip(args[1..]),
            "mount-tar" => RunMountTar(args[1..]),
            "mount-s3" => RunMountS3(args[1..]),
            "mount-pq" => PqCommands.MountPq(args[1..]),
            "unmount" => RunUnmount(args[1..]),
            "torture" => RunTorture(args[1..]),
            "status" => RunStatus(args[1..]),
            "dehydrate" => RunDehydrate(args[1..]),
            "pin" => RunPin(args[1..], CF_PIN_STATE.CF_PIN_STATE_PINNED),
            "unpin" => RunPin(args[1..], CF_PIN_STATE.CF_PIN_STATE_UNPINNED),
            "shell-probe" => RunShellProbe(args[1..]),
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
        Console.WriteLine($"hydrant {VersionString} - NativeAOT .NET 11 Cloud Files API placeholder provider");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  hydrant --dump-abi");
        Console.WriteLine("  hydrant init-store <storePath> [--small-files N] [--large-file-mb N] [--torture-files N] [--seed N]");
        Console.WriteLine("  hydrant mount <storePath> <syncRootPath> [--policy partial|progressive|full] [--hydrate-mode range|whole-file] [--lazy-tree] [--validate-data] [--require-signature PUB] [--cache-dir DIR] [--prefetch N] [--tui]");
        Console.WriteLine("  hydrant mount-http <urlOrManifestJson> <syncRootPath> [--policy partial|progressive|full] [--token BEARER] [--lazy-tree] [--cache-dir DIR]");
        Console.WriteLine("  hydrant mount-hf <org/repo> <syncRootPath> [--type model|dataset] [--revision main] [--token HF_TOKEN] [--lazy-tree] [--cache-dir DIR]");
        Console.WriteLine("  hydrant mount-zip <zipUrl> <syncRootPath> [--policy partial|progressive|full] [--token BEARER] [--lazy-tree] [--cache-dir DIR]");
        Console.WriteLine("  hydrant mount-tar <file.tar|https-url> <syncRootPath> [--policy partial|progressive|full] [--token BEARER] [--lazy-tree] [--cache-dir DIR]");
        Console.WriteLine("  hydrant mount-s3 <endpointUrl> <bucket> <syncRootPath> [--prefix p/] [--region us-east-1] [--access-key K] [--secret-key S] [--session-token T] [--lazy-tree] [--cache-dir DIR]");
        Console.WriteLine("  hydrant inspect-remote <fileOrHttpUrl> [--token BEARER]");
        Console.WriteLine("  hydrant keygen-pq <outPrefix>");
        Console.WriteLine("  hydrant pack-pq <inputFile> <out.hpq> <recipient.pqpub> [--chunk-kb 64]");
        Console.WriteLine("  hydrant mount-pq <file.hpq|https-url> <syncRootPath> <recipient.pqkey> [--policy ...] [--token BEARER] [--cache-dir DIR]");
        Console.WriteLine("  hydrant sign <fileOrStore> <signer.sigkey>   |   hydrant sign-manifest <storeDir> <signer.sigkey>   |   hydrant verify <fileOrStore> <signer.sigpub>");
        Console.WriteLine("  hydrant unmount <syncRootPath>");
        Console.WriteLine("  hydrant status <path>   |   hydrant dehydrate <path>   |   hydrant pin <path> [--recurse]   |   hydrant unpin <path> [--recurse]");
        Console.WriteLine("  hydrant torture <syncRootPath> --store <storePath> [--readers 64] [--cancel-rate 0.35] [--rounds 3] [--seed 42] [--dehydrate-between-rounds]");
        Console.WriteLine("  hydrant shell-probe <syncRootPath> [--mode check|register-registry|unregister-registry]");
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
            Console.Error.WriteLine("Usage: hydrant mount <storePath> <syncRootPath> [--policy partial|progressive|full] [--hydrate-mode range|whole-file] [--lazy-tree] [--latency-ms N] [--jitter-ms N] [--fail-rate R] [--workers N]");
            return 1;
        }

        string storePath = args[0];
        string syncRoot = args[1];
        if (!PqCommands.EnforceMountSignatureIfRequired(storePath, args))
        {
            return 2;
        }
        var policy = ParsePolicy(GetStringOption(args, "--policy", "partial"));
        var mode = ParseHydrateMode(GetStringOption(args, "--hydrate-mode", "range"));

        int latencyMs = GetIntOption(args, "--latency-ms", 0);
        int jitterMs = GetIntOption(args, "--jitter-ms", 0);
        double failRate = GetDoubleOption(args, "--fail-rate", 0.0);
        int workers = GetIntOption(args, "--workers", 16);

        var store = new ContentAddressedStore(storePath);
        IBlobStore backend = (latencyMs > 0 || jitterMs > 0 || failRate > 0.0)
            ? new FaultInjectingStore(store, new FaultInjectionOptions(latencyMs, jitterMs, failRate))
            : store;
        var manifest = store.LoadManifest();
        return ServeSyncRoot(syncRoot, backend, manifest, mode, policy, workers, args);
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunMountHttp(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: hydrant mount-http <urlOrManifestJsonPath> <syncRootPath> [--policy partial|progressive|full] [--token BEARER] [--workers N]");
            return 1;
        }

        string source = args[0];
        string syncRoot = args[1];
        if (!PqCommands.EnforceMountSignatureIfRequired(source, args))
        {
            return 2;
        }
        var policy = ParsePolicy(GetStringOption(args, "--policy", "partial"));
        var mode = ParseHydrateMode(GetStringOption(args, "--hydrate-mode", "range"));
        int workers = GetIntOption(args, "--workers", 16);
        string? token = FindOptionValue(args, "--token");

        HttpRangeBlobStore store;
        if (File.Exists(source))
        {
            string json = File.ReadAllText(source);
            store = HttpRangeBlobStore.FromManifestJsonAsync(json, bearerToken: token).GetAwaiter().GetResult();
        }
        else if (Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) &&
                 (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            store = HttpRangeBlobStore.FromSingleUrlAsync(uri, bearerToken: token).GetAwaiter().GetResult();
        }
        else
        {
            Console.Error.WriteLine($"'{source}' is neither an existing JSON manifest file nor an http(s):// URL.");
            return 1;
        }

        using (store)
        {
            long totalBytes = store.Manifest.Files.Sum(f => f.Size);
            Console.WriteLine($"Probed HTTP source: {store.Manifest.Files.Count} file(s), {totalBytes:N0} logical bytes (0 payload bytes downloaded).");
            return ServeSyncRoot(syncRoot, store, store.Manifest, mode, policy, workers, args);
        }
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunMountHuggingFace(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: hydrant mount-hf <org/repo> <syncRootPath> [--type model|dataset] [--revision main] [--token HF_TOKEN] [--policy partial|progressive|full] [--workers N]");
            return 1;
        }

        string repoId = args[0];
        string syncRoot = args[1];
        string repoType = GetStringOption(args, "--type", "model");
        string revision = GetStringOption(args, "--revision", "main");
        string? token = FindOptionValue(args, "--token");
        string? endpointRaw = FindOptionValue(args, "--endpoint");
        Uri? endpoint = endpointRaw is not null ? new Uri(endpointRaw, UriKind.Absolute) : null;
        var policy = ParsePolicy(GetStringOption(args, "--policy", "partial"));
        var mode = ParseHydrateMode(GetStringOption(args, "--hydrate-mode", "range"));
        int workers = GetIntOption(args, "--workers", 16);

        using var store = HttpRangeBlobStore.FromHuggingFaceRepoAsync(
            repoId,
            repoType: repoType,
            revision: revision,
            bearerToken: token,
            baseEndpoint: endpoint).GetAwaiter().GetResult();

        long totalBytes = store.Manifest.Files.Sum(f => f.Size);
        Console.WriteLine($"Resolved HuggingFace {repoType} '{repoId}@{revision}': {store.Manifest.Files.Count} file(s), {totalBytes:N0} logical bytes (0 payload bytes downloaded).");
        return ServeSyncRoot(syncRoot, store, store.Manifest, mode, policy, workers, args);
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunMountZip(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: hydrant mount-zip <zipUrl> <syncRootPath> [--policy partial|progressive|full] [--token BEARER] [--workers N]");
            return 1;
        }

        string zipUrlRaw = args[0];
        string syncRoot = args[1];
        if (!Uri.TryCreate(zipUrlRaw, UriKind.Absolute, out Uri? zipUri) ||
            (zipUri.Scheme != Uri.UriSchemeHttp && zipUri.Scheme != Uri.UriSchemeHttps))
        {
            Console.Error.WriteLine($"Expected an http(s):// URL for mount-zip, got '{zipUrlRaw}'.");
            return 1;
        }

        string? token = FindOptionValue(args, "--token");
        var policy = ParsePolicy(GetStringOption(args, "--policy", "partial"));
        var mode = ParseHydrateMode(GetStringOption(args, "--hydrate-mode", "range"));
        int workers = GetIntOption(args, "--workers", 16);

        using var store = RemoteZipBlobStore.OpenAsync(zipUri, bearerToken: token).GetAwaiter().GetResult();
        long uncompressedTotal = store.Manifest.Files.Sum(f => f.Size);
        Console.WriteLine(
            $"Mounted remote ZIP Central Directory: {store.Manifest.Files.Count} file(s), " +
            $"{uncompressedTotal:N0} logical bytes from {store.ArchiveTotalBytes:N0} B archive " +
            $"(fetched only {store.MetadataBytesFetched:N0} B of Central Directory metadata).");
        return ServeSyncRoot(syncRoot, store, store.Manifest, mode, policy, workers, args);
    }

    private static int RunInspectRemote(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: hydrant inspect-remote <fileOrHttpUrl> [--token BEARER]");
            return 1;
        }

        string target = args[0];
        string? token = FindOptionValue(args, "--token");
        using IRangeSource source = Uri.TryCreate(target, UriKind.Absolute, out Uri? uri) &&
                                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? HttpRangeSource.OpenAsync(uri, bearerToken: token).GetAwaiter().GetResult()
            : new FileRangeSource(target);

        string lower = target.Split('?')[0].ToLowerInvariant();
        if (lower.EndsWith(".safetensors", StringComparison.Ordinal))
        {
            var info = RemoteFormatInspector.InspectSafeTensorsAsync(source).GetAwaiter().GetResult();
            Console.WriteLine($"SafeTensors: {info.TotalFileBytes:N0} bytes total, {info.HeaderBytes:N0} bytes header, {info.Tensors.Count} tensor(s):");
            foreach (var t in info.Tensors.Take(40))
            {
                Console.WriteLine($"  {t.Name}  dtype={t.DType}  shape=[{string.Join(',', t.Shape)}]  bytes={t.ByteLength:N0}");
            }
            if (info.Tensors.Count > 40)
            {
                Console.WriteLine($"  ... and {info.Tensors.Count - 40} more tensor(s).");
            }
            return 0;
        }
        if (lower.EndsWith(".parquet", StringComparison.Ordinal))
        {
            var info = RemoteFormatInspector.InspectParquetAsync(source).GetAwaiter().GetResult();
            Console.WriteLine($"Parquet: {info.TotalFileBytes:N0} bytes total, footer={info.FooterLength:N0} bytes, valid PAR1={info.ValidMagic}.");
            return 0;
        }
        if (lower.EndsWith(".tar", StringComparison.Ordinal))
        {
            var entries = RemoteFormatInspector.ScanTarAsync(source, target).GetAwaiter().GetResult();
            Console.WriteLine($"TAR: {entries.Count} file(s), {entries.Sum(e => e.Size):N0} logical bytes.");
            foreach (var e in entries.Take(40))
            {
                Console.WriteLine($"  {e.RelativePath}  ({e.Size:N0} bytes)");
            }
            return 0;
        }

        Console.Error.WriteLine("Supported extensions: .safetensors, .parquet, .tar");
        return 1;
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunMountTar(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: hydrant mount-tar <file.tar|httpsUrl> <syncRootPath> [--policy partial|progressive|full] [--token BEARER]");
            return 1;
        }

        string target = args[0];
        string syncRoot = args[1];
        if (!PqCommands.EnforceMountSignatureIfRequired(target, args))
        {
            return 2;
        }
        string? token = FindOptionValue(args, "--token");
        IRangeSource source = Uri.TryCreate(target, UriKind.Absolute, out Uri? uri) &&
                              (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? HttpRangeSource.OpenAsync(uri, bearerToken: token).GetAwaiter().GetResult()
            : new FileRangeSource(target);

        using var store = RemoteTarBlobStore.OpenAsync(source, target).GetAwaiter().GetResult();
        Console.WriteLine($"Mounted TAR: {store.Manifest.Files.Count} file(s), {store.Manifest.Files.Sum(f => f.Size):N0} logical bytes.");
        return ServeSyncRootPublic(syncRoot, store, store.Manifest, args);
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunMountS3(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: hydrant mount-s3 <endpointUrl> <bucket> <syncRootPath> [--prefix p/] [--region us-east-1] [--access-key K] [--secret-key S] [--session-token T]");
            return 1;
        }

        var endpoint = new Uri(args[0], UriKind.Absolute);
        string bucket = args[1];
        string syncRoot = args[2];
        string prefix = GetStringOption(args, "--prefix", string.Empty);
        string region = GetStringOption(args, "--region", Environment.GetEnvironmentVariable("AWS_REGION") ?? "us-east-1");
        string accessKey = FindOptionValue(args, "--access-key") ?? Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID") ?? string.Empty;
        string secretKey = FindOptionValue(args, "--secret-key") ?? Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY") ?? string.Empty;
        string? sessionToken = FindOptionValue(args, "--session-token") ?? Environment.GetEnvironmentVariable("AWS_SESSION_TOKEN");

        if (string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey))
        {
            Console.Error.WriteLine("Missing S3 credentials. Pass --access-key/--secret-key or set AWS_ACCESS_KEY_ID/AWS_SECRET_ACCESS_KEY.");
            return 1;
        }

        using var store = S3Mount.OpenAsync(endpoint, bucket, prefix, region, accessKey, secretKey, sessionToken).GetAwaiter().GetResult();
        Console.WriteLine($"Mounted S3 '{bucket}/{prefix}' ({region}): {store.Manifest.Files.Count} object(s), {store.Manifest.Files.Sum(f => f.Size):N0} logical bytes.");
        return ServeSyncRootPublic(syncRoot, store, store.Manifest, args);
    }

    [SupportedOSPlatform("windows10.0.16299")]
    internal static int ServeSyncRootPublic(string syncRoot, IBlobStore backend, StoreManifest manifest, string[] args)
        => ServeSyncRoot(
            syncRoot,
            backend,
            manifest,
            ParseHydrateMode(GetStringOption(args, "--hydrate-mode", "range")),
            ParsePolicy(GetStringOption(args, "--policy", "partial")),
            GetIntOption(args, "--workers", 16),
            args);

    [SupportedOSPlatform("windows10.0.16299")]
    private static int ServeSyncRoot(
        string syncRoot,
        IBlobStore backend,
        StoreManifest manifest,
        HydrateMode mode,
        CF_HYDRATION_POLICY_PRIMARY policy,
        int workers,
        string[] args)
    {
        IBlobStore activeBackend = backend;
        TieredCacheBlobStore? cache = null;
        AdaptivePrefetchBlobStore? prefetcher = null;

        string? cacheDir = FindOptionValue(args, "--cache-dir");
        if (!string.IsNullOrWhiteSpace(cacheDir))
        {
            double maxGb = GetDoubleOption(args, "--cache-max-gb", 0);
            long maxBytes = maxGb > 0
                ? Math.Max(TieredCacheBlobStore.BlockSize, (long)(maxGb * 1024.0 * 1024.0 * 1024.0))
                : Math.Max(1, GetIntOption(args, "--cache-max-mb", 1024)) * 1024L * 1024L;
            cache = new TieredCacheBlobStore(activeBackend, cacheDir, maxBytes);
            activeBackend = cache;
            Console.WriteLine($"Enabled persistent NVMe 64 KB block cache at '{cacheDir}' (limit={maxBytes / (1024 * 1024)} MiB).");
        }

        int prefetchWindow = GetIntOption(args, "--prefetch", 0);
        if (prefetchWindow > 0)
        {
            prefetcher = new AdaptivePrefetchBlobStore(activeBackend, prefetchWindow);
            activeBackend = prefetcher;
            Console.WriteLine($"Enabled adaptive stride prefetcher (window={prefetchWindow} x 64 KB blocks).");
        }

        bool lazyTree = HasFlag(args, "--lazy-tree");
        bool validateData = HasFlag(args, "--validate-data");
        bool useTui = HasFlag(args, "--tui");
        LiveTuiRenderer? tuiRenderer = useTui ? new LiveTuiRenderer() : null;
        var trace = new HydrationTraceLog(
            consoleSink: useTui ? null : Console.WriteLine,
            eventSink: tuiRenderer is null ? null : ev => tuiRenderer.Observe(in ev));

        using var provider = new CfSyncProvider(
            syncRoot,
            activeBackend,
            trace,
            mode,
            policy,
            workers,
            lazyTree: lazyTree,
            validateData: validateData);
        provider.RegisterAndPopulate(manifest);
        provider.Connect();

        using var tui = tuiRenderer is null
            ? null
            : new LiveTuiDashboard(tuiRenderer, trace, policy.ToString(), mode.ToString(), cache);

        using var exitEvent = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            exitEvent.Set();
        };

        if (!useTui)
        {
            Console.WriteLine("Hydrant connected. Press Ctrl+C to disconnect cleanly.");
        }
        exitEvent.Wait();
        tui?.Dispose();
        prefetcher?.Dispose();
        string cachePart = cache is null ? string.Empty : $" cacheHits={cache.Hits} cacheMisses={cache.Misses} evictions={cache.Evictions}";
        string lazyPart = lazyTree ? $" lazyDirs={provider.LazyDirectoriesPopulated} lazyPlaceholders={provider.LazyPlaceholdersTransferred}" : string.Empty;
        string valPart = validateData ? $" validatedChunks={provider.Verifier.VerifiedChunks} valFailures={provider.Verifier.FailedValidations}" : string.Empty;
        Console.WriteLine($"Disconnecting. requested={trace.TotalRequestedBytes}B transferred={trace.TotalTransferredBytes}B skipped={trace.TotalCancelledBytesSkipped}B failures={trace.TotalFailures}{cachePart}{lazyPart}{valPart}");
        return 0;
    }

    private static CF_HYDRATION_POLICY_PRIMARY ParsePolicy(string policyStr) => policyStr.ToLowerInvariant() switch
    {
        "partial" => CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_PARTIAL,
        "progressive" => CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_PROGRESSIVE,
        "full" => CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL,
        _ => throw new ArgumentException($"Unknown policy: {policyStr}"),
    };

    private static HydrateMode ParseHydrateMode(string modeStr) => modeStr.ToLowerInvariant() switch
    {
        "whole-file" => HydrateMode.WholeFile,
        _ => HydrateMode.Range,
    };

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

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunTorture(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: hydrant torture <syncRootPath> --store <storePath> [--readers 64] [--cancel-rate 0.35] [--rounds 3] [--seed 42] [--dehydrate-between-rounds]");
            return 1;
        }

        string syncRoot = args[0];
        string? storePath = FindOptionValue(args, "--store");
        if (string.IsNullOrWhiteSpace(storePath))
        {
            Console.Error.WriteLine("Missing required --store <storePath> argument.");
            return 1;
        }

        int readers = GetIntOption(args, "--readers", 64);
        double cancelRate = GetDoubleOption(args, "--cancel-rate", 0.35);
        int rounds = GetIntOption(args, "--rounds", 3);
        int seed = GetIntOption(args, "--seed", 42);
        bool dehydrateBetweenRounds = HasFlag(args, "--dehydrate-between-rounds");

        return TortureHarness.Run(syncRoot, storePath, readers, cancelRate, rounds, seed, dehydrateBetweenRounds);
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunStatus(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: hydrant status <path>");
            return 1;
        }
        PlaceholderInspector.PrintStatus(args[0]);
        return 0;
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunDehydrate(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: hydrant dehydrate <path>");
            return 1;
        }
        return PlaceholderInspector.Dehydrate(args[0]);
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunPin(string[] args, CF_PIN_STATE pinState)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine($"Usage: hydrant {(pinState == CF_PIN_STATE.CF_PIN_STATE_PINNED ? "pin" : "unpin")} <path> [--recurse]");
            return 1;
        }
        return PlaceholderInspector.SetPinState(args[0], pinState, HasFlag(args, "--recurse"));
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunShellProbe(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: hydrant shell-probe <syncRootPath> [--mode check|register-registry|unregister-registry]");
            return 1;
        }
        string mode = GetStringOption(args, "--mode", "check");
        return ShellIntegrationProbe.Run(args[0], mode);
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

    internal static bool HasFlag(string[] args, string name)
        => args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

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
