using System.Runtime.Versioning;
using System.Text.Json;
using Hydrant.Core;
using Hydrant.Interop;

namespace Hydrant.Cli;

internal static class Program
{
    public const string VersionString = "0.10.0";

    private static int Main(string[] args)
    {
        try
        {
            return MainCore(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {FriendlyErrors.FormatException(ex)}");
            return 1;
        }
    }

    private static int MainCore(string[] args)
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
            case "journal": return JournalCommands.Dump(args[1..]);
            case "journal-crash-test": return JournalCommands.CrashTest(args[1..]);
            case "journal-crash-child": return JournalCommands.CrashChild(args[1..]);
            case "keygen-pq": return PqCommands.KeygenPq(args[1..]);
            case "pack-pq": return PqCommands.PackPq(args[1..]);
            case "sign":
            case "sign-manifest": return PqCommands.Sign(args[1..]);
            case "verify": return PqCommands.Verify(args[1..]);
            case "inspect-remote": return RunInspectRemote(args[1..]);
            case "ctl": return RunControlClient(args[1..]);
            case "mounts": return RunMountsList(args[1..]);
            case "mount-add": return RunMountAdd(args[1..]);
            case "mount-remove": return RunMountRemove(args[1..]);
            case "sync": return SyncCommands.Sync(args[1..]);
            case "conflicts": return SyncCommands.Conflicts(args[1..]);
            case "subscribe": return SyncCommands.Subscribe(args[1..]);
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
        {
            Console.Error.WriteLine($"Command '{cmd}' requires Windows 10 1709 / Windows 11 with cldflt.sys.");
            return 1;
        }

        return cmd switch
        {
            "mount" or "mount-http" or "mount-hf" or "mount-zip" or "mount-tar" or "mount-s3" or "mount-gdrive" => RunSingleMountCommand(cmd, args[1..]),
            "mount-pq" => PqCommands.MountPq(args[1..]),
            "daemon" => RunDaemon(args[1..]),
            "service" => ServiceHost.Run(args[1..]),
            "unmount" => RunUnmount(args[1..]),
            "torture" => RunTorture(args[1..]),
            "status" => RunStatus(args[1..]),
            "doctor" => DoctorCommand.Run(args[1..]),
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
        Console.WriteLine("  hydrant doctor [path]");
        Console.WriteLine("  hydrant --dump-abi");
        Console.WriteLine("  hydrant init-store <storePath> [--small-files N] [--large-file-mb N] [--torture-files N] [--seed N]");
        Console.WriteLine("  hydrant journal <dir> [--from LSN]                    print a sync journal");
        Console.WriteLine("  hydrant journal-crash-test [--rounds N]                kill a journal writer at random points and check no acknowledged append is lost");
        Console.WriteLine("  hydrant mount <storePath> <syncRootPath> [--policy auto|full|partial|progressive] [--unsafe-on-demand] [--streaming|--force-streaming] [--hydrate-mode range|whole-file] [--lazy-tree] [--validate-data] [--require-signature PUB] [--cache-dir DIR] [--dedup] [--prefetch N] [--max-local-gb N|--max-local-mb N] [--max-mbps N] [--drive-letter H:] [--icon PATH.ico] [--label NAME] [--http-client raw|sockets|http2|http3] [--trace-timing] [--journal DIR] [--verbose] [--tui]");
        Console.WriteLine("  hydrant mount-http <urlOrManifestJson> <syncRootPath> [mount options...]");
        Console.WriteLine("  hydrant mount-hf <org/repo> <syncRootPath> [--type model|dataset] [--revision main] [--token HF_TOKEN] [mount options...]");
        Console.WriteLine("  hydrant mount-gdrive <folderId|root> <syncRootPath> [--token ACCESS_TOKEN | --oauth-client ID [--oauth-secret SECRET]] [--token-file PATH] [mount options...]");
        Console.WriteLine("  hydrant mount-zip <zipUrl> <syncRootPath> [mount options...]");
        Console.WriteLine("  hydrant mount-tar <file.tar|https-url> <syncRootPath> [mount options...]");
        Console.WriteLine("  hydrant mount-s3 <endpointUrl> <bucket> <syncRootPath> [--prefix p/] [--region us-east-1] [--access-key K] [--secret-key S] [--sync --journal DIR [--sync-interval S] [--device NAME] [--sync-pipe hydrant-sync]] [mount options...]");
        Console.WriteLine("  hydrant mount-pq <file.hpq|https-url> <syncRootPath> <recipient.pqkey> [mount options...]");
        Console.WriteLine("  hydrant inspect-remote <fileOrHttpUrl> [--token BEARER]");
        Console.WriteLine("  hydrant keygen-pq <outPrefix>   |   hydrant pack-pq <in> <out.hpq> <recipient.pqpub> [--chunk-kb 64]");
        Console.WriteLine("  hydrant sign <fileOrStore> <signer.sigkey>   |   hydrant sign-manifest <storeDir> <signer.sigkey>   |   hydrant verify <fileOrStore> <signer.sigpub>");
        Console.WriteLine("  hydrant daemon [--config mounts.json] [--pipe hydrant-ctl]");
        Console.WriteLine("  hydrant service [--config mounts.json | <mountCommand> <args...>]");
        Console.WriteLine("  hydrant mounts [--json] [--pipe hydrant-ctl]");
        Console.WriteLine("  hydrant mount-add <mountCommand> <args...> [--pipe hydrant-ctl]");
        Console.WriteLine("  hydrant mount-remove <syncRootPath> [--unmount] [--pipe hydrant-ctl]");
        Console.WriteLine("  hydrant ctl <status|mounts|timing|dehydrate-all|stop> [--pipe hydrant-ctl]");
        SyncCommands.PrintUsage();
        Console.WriteLine("  hydrant unmount <syncRootPath>   |   hydrant status <path>   |   hydrant dehydrate <path>   |   hydrant pin/unpin <path> [--recurse]");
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
    internal static int RunSingleMountCommand(string mountCmd, string[] args)
    {
        if (!ValidateMountArgCount(mountCmd, args))
        {
            return 1;
        }

        string pipeName = GetStringOption(args, "--pipe", ControlPlaneServer.DefaultPipeName);
        bool useTui = HasFlag(args, "--tui");

        ActiveMountSession session;
        try
        {
            session = CreateMountSession(mountCmd, args, allowTui: true);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Signature", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        using var host = new MultiMountHost(pipeName);
        host.AddSession(session);

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            host.RequestLocalStop();
        };

        if (!useTui)
        {
            Console.WriteLine($"Hydrant connected (IPC: \\\\.\\pipe\\{pipeName}). Press Ctrl+C to disconnect cleanly.");
        }

        host.WaitUntilStopped();
        var summary = session.ToSummary();
        string? timingTable = session.Timing?.FormatTable();
        host.Dispose();

        string cachePart = summary.CacheHits + summary.CacheMisses > 0
            ? $" cacheHits={summary.CacheHits} cacheMisses={summary.CacheMisses}"
            : string.Empty;
        string valPart = summary.ValidateData ? $" validatedChunks={summary.ValidatedChunks}" : string.Empty;
        string quotaPart = summary.QuotaEvictions > 0 ? $" quotaEvictions={summary.QuotaEvictions}" : string.Empty;
        Console.WriteLine($"Disconnecting. requested={summary.RequestedBytes}B transferred={summary.TransferredBytes}B skipped={summary.CancelledBytesSkipped}B failures={summary.Failures}{cachePart}{valPart}{quotaPart}");
        if (timingTable is not null)
        {
            Console.WriteLine(timingTable);
        }
        return 0;
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static int RunDaemon(string[] args)
    {
        string pipeName = GetStringOption(args, "--pipe", ControlPlaneServer.DefaultPipeName);
        string? configPath = FindOptionValue(args, "--config");

        using var host = new MultiMountHost(pipeName);
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            host.LoadConfigFile(configPath);
        }

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            host.RequestLocalStop();
        };

        Console.WriteLine($"Hydrant multi-mount daemon running ({host.Count} active mount(s), IPC: \\\\.\\pipe\\{pipeName}). Press Ctrl+C or `hydrant ctl stop` to exit.");
        host.WaitUntilStopped();
        return 0;
    }

    [SupportedOSPlatform("windows10.0.16299")]
    internal static int RunDaemonOrSingleMountUnderService(string[] args, CancellationToken stopToken, Action? onReady = null)
    {
        string pipeName = GetStringOption(args, "--pipe", ControlPlaneServer.DefaultPipeName);
        string? configPath = FindOptionValue(args, "--config");

        using var host = new MultiMountHost(pipeName, stopToken);
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            host.LoadConfigFile(configPath);
        }
        else if (args.Length >= 3 && args[0].StartsWith("mount", StringComparison.OrdinalIgnoreCase))
        {
            host.AddSession(CreateMountSession(args[0].ToLowerInvariant(), args[1..], allowTui: false));
        }

        onReady?.Invoke();
        host.WaitUntilStopped();
        return 0;
    }

    [SupportedOSPlatform("windows10.0.16299")]
    internal static ActiveMountSession CreateMountSession(string mountCmd, string[] args, bool allowTui)
    {
        string cmd = mountCmd.ToLowerInvariant();
        IBlobStore rawBackend;
        IDisposable? ownedBackend = null;
        StoreManifest manifest;
        string syncRoot;
        string sourceLabel;
        Func<FileSyncJournal, string, IChangeFeed, IDisposable>? startSync = null;

        switch (cmd)
        {
            case "mount":
            {
                if (args.Length < 2) throw new ArgumentException("Usage: mount <storePath> <syncRootPath>");
                string storePath = args[0];
                syncRoot = args[1];
                sourceLabel = storePath;
                if (!PqCommands.EnforceMountSignatureIfRequired(storePath, args))
                {
                    throw new InvalidOperationException("Signature verification failed.");
                }

                int latencyMs = GetIntOption(args, "--latency-ms", 0);
                int jitterMs = GetIntOption(args, "--jitter-ms", 0);
                double failRate = GetDoubleOption(args, "--fail-rate", 0.0);
                var cas = new ContentAddressedStore(storePath);
                rawBackend = (latencyMs > 0 || jitterMs > 0 || failRate > 0.0)
                    ? new FaultInjectingStore(cas, new FaultInjectionOptions(latencyMs, jitterMs, failRate))
                    : cas;
                manifest = cas.LoadManifest();
                break;
            }

            case "mount-http":
            {
                if (args.Length < 2) throw new ArgumentException("Usage: mount-http <urlOrManifestJson> <syncRootPath>");
                string source = args[0];
                syncRoot = args[1];
                sourceLabel = source;
                if (!PqCommands.EnforceMountSignatureIfRequired(source, args))
                {
                    throw new InvalidOperationException("Signature verification failed.");
                }
                string? token = FindOptionValue(args, "--token");
                HttpClientMode httpClientMode = HttpRangeBlobStore.ParseHttpClientMode(GetStringOption(args, "--http-client", TransportPolicy.DefaultOptionValue(MountSourceKind.Http)));
                HttpRangeBlobStore store = File.Exists(source)
                    ? HttpRangeBlobStore.FromManifestJsonAsync(File.ReadAllText(source), bearerToken: token, clientMode: httpClientMode).GetAwaiter().GetResult()
                    : Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                        ? HttpRangeBlobStore.FromSingleUrlAsync(uri, bearerToken: token, clientMode: httpClientMode).GetAwaiter().GetResult()
                        : throw new ArgumentException($"'{source}' is neither an existing JSON manifest file nor an http(s):// URL.");
                ownedBackend = store;
                rawBackend = store;
                manifest = store.Manifest;
                Console.WriteLine($"Probed HTTP source: {manifest.Files.Count} file(s), {manifest.Files.Sum(f => f.Size):N0} logical bytes (0 payload bytes downloaded).");
                break;
            }

            case "mount-hf":
            {
                if (args.Length < 2) throw new ArgumentException("Usage: mount-hf <org/repo> <syncRootPath>");
                string repoId = args[0];
                syncRoot = args[1];
                sourceLabel = repoId;
                string repoType = GetStringOption(args, "--type", "model");
                string revision = GetStringOption(args, "--revision", "main");
                string? token = FindOptionValue(args, "--token");
                string? endpointRaw = FindOptionValue(args, "--endpoint");
                Uri? endpoint = endpointRaw is not null ? new Uri(endpointRaw, UriKind.Absolute) : null;
                HttpClientMode httpClientMode = HttpRangeBlobStore.ParseHttpClientMode(GetStringOption(args, "--http-client", TransportPolicy.DefaultOptionValue(MountSourceKind.HuggingFace)));
                var store = HttpRangeBlobStore.FromHuggingFaceRepoAsync(repoId, repoType, revision, token, endpoint, clientMode: httpClientMode).GetAwaiter().GetResult();
                ownedBackend = store;
                rawBackend = store;
                manifest = store.Manifest;
                Console.WriteLine($"Resolved HuggingFace {repoType} '{repoId}@{revision}': {manifest.Files.Count} file(s), {manifest.Files.Sum(f => f.Size):N0} logical bytes (0 payload bytes downloaded).");
                break;
            }

            case "mount-gdrive":
            {
                if (args.Length < 2) throw new ArgumentException("Usage: mount-gdrive <folderId|root> <syncRootPath>");
                string folderId = args[0];
                syncRoot = args[1];
                sourceLabel = $"gdrive:{folderId}";
                string? tokenArg = FindOptionValue(args, "--token");
                string? oauthClient = FindOptionValue(args, "--oauth-client");
                string? oauthSecret = FindOptionValue(args, "--oauth-secret");
                string? tokenFile = FindOptionValue(args, "--token-file");
                string? endpointRaw = FindOptionValue(args, "--endpoint");
                Uri? apiBase = endpointRaw is not null ? new Uri(endpointRaw, UriKind.Absolute) : null;
                HttpClientMode httpClientMode = HttpRangeBlobStore.ParseHttpClientMode(GetStringOption(args, "--http-client", TransportPolicy.DefaultOptionValue(MountSourceKind.GoogleDrive)));

                string accessToken = GoogleDriveBlobStore.ResolveAccessTokenAsync(
                    tokenArg, oauthClient, oauthSecret, tokenFile, Console.Out).GetAwaiter().GetResult();
                var store = GoogleDriveBlobStore.OpenAsync(folderId, accessToken, apiBase, clientMode: httpClientMode).GetAwaiter().GetResult();
                ownedBackend = store;
                rawBackend = store;
                manifest = store.Manifest;
                Console.WriteLine(
                    $"Resolved Google Drive '{folderId}': {manifest.Files.Count} file(s), " +
                    $"{manifest.Files.Sum(f => f.Size):N0} logical bytes (0 payload bytes downloaded" +
                    (store.SkippedVirtualDocs > 0 ? $", skipped {store.SkippedVirtualDocs} Google Docs virtual items" : "") + ").");
                break;
            }

            case "mount-zip":
            {
                if (args.Length < 2) throw new ArgumentException("Usage: mount-zip <zipUrl> <syncRootPath>");
                string zipUrlRaw = args[0];
                syncRoot = args[1];
                sourceLabel = zipUrlRaw;
                if (!Uri.TryCreate(zipUrlRaw, UriKind.Absolute, out Uri? zipUri) ||
                    (zipUri.Scheme != Uri.UriSchemeHttp && zipUri.Scheme != Uri.UriSchemeHttps))
                {
                    throw new ArgumentException($"Expected an http(s):// URL for mount-zip, got '{zipUrlRaw}'.");
                }
                var store = RemoteZipBlobStore.OpenAsync(zipUri, bearerToken: FindOptionValue(args, "--token")).GetAwaiter().GetResult();
                ownedBackend = store;
                rawBackend = store;
                manifest = store.Manifest;
                Console.WriteLine(
                    $"Mounted remote ZIP Central Directory: {manifest.Files.Count} file(s), " +
                    $"{manifest.Files.Sum(f => f.Size):N0} logical bytes from {store.ArchiveTotalBytes:N0} B archive " +
                    $"(fetched only {store.MetadataBytesFetched:N0} B of Central Directory metadata).");
                break;
            }

            case "mount-tar":
            {
                if (args.Length < 2) throw new ArgumentException("Usage: mount-tar <file.tar|httpsUrl> <syncRootPath>");
                string target = args[0];
                syncRoot = args[1];
                sourceLabel = target;
                if (!PqCommands.EnforceMountSignatureIfRequired(target, args))
                {
                    throw new InvalidOperationException("Signature verification failed.");
                }
                IRangeSource source = Uri.TryCreate(target, UriKind.Absolute, out Uri? uri) &&
                                      (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                    ? HttpRangeSource.OpenAsync(uri, bearerToken: FindOptionValue(args, "--token")).GetAwaiter().GetResult()
                    : new FileRangeSource(target);
                var store = RemoteTarBlobStore.OpenAsync(source, target).GetAwaiter().GetResult();
                ownedBackend = store;
                rawBackend = store;
                manifest = store.Manifest;
                Console.WriteLine($"Mounted TAR: {manifest.Files.Count} file(s), {manifest.Files.Sum(f => f.Size):N0} logical bytes.");
                break;
            }

            case "mount-s3":
            {
                if (args.Length < 3) throw new ArgumentException("Usage: mount-s3 <endpointUrl> <bucket> <syncRootPath>");
                var endpoint = new Uri(args[0], UriKind.Absolute);
                string bucket = args[1];
                syncRoot = args[2];
                string prefix = GetStringOption(args, "--prefix", string.Empty);
                sourceLabel = $"{bucket}/{prefix}";
                string region = GetStringOption(args, "--region", Environment.GetEnvironmentVariable("AWS_REGION") ?? "us-east-1");
                string accessKey = FindOptionValue(args, "--access-key") ?? Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID") ?? string.Empty;
                string secretKey = FindOptionValue(args, "--secret-key") ?? Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY") ?? string.Empty;
                string? sessionToken = FindOptionValue(args, "--session-token") ?? Environment.GetEnvironmentVariable("AWS_SESSION_TOKEN");
                if (string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey))
                {
                    throw new ArgumentException("Missing S3 credentials (--access-key/--secret-key or AWS_ACCESS_KEY_ID/AWS_SECRET_ACCESS_KEY).");
                }
                HttpClientMode httpClientMode = HttpRangeBlobStore.ParseHttpClientMode(GetStringOption(args, "--http-client", TransportPolicy.DefaultOptionValue(MountSourceKind.S3)));
                var store = S3Mount.OpenAsync(endpoint, bucket, prefix, region, accessKey, secretKey, sessionToken, clientMode: httpClientMode).GetAwaiter().GetResult();
                ownedBackend = store;
                rawBackend = store;
                manifest = store.Manifest;
                Console.WriteLine($"Mounted S3 '{bucket}/{prefix}' ({region}): {manifest.Files.Count} object(s), {manifest.Files.Sum(f => f.Size):N0} logical bytes.");
                if (HasFlag(args, "--sync"))
                {
                    string root = syncRoot;
                    startSync = (journal, dir, changes) => MountSync.Start(
                        root, dir, journal, changes, store, endpoint, bucket, prefix, region, accessKey, secretKey, sessionToken, args, Console.WriteLine);
                }
                break;
            }

            case "mount-pq":
            {
                var (pqStore, label, root) = PqCommands.OpenPqStore(args);
                ownedBackend = pqStore;
                rawBackend = pqStore;
                manifest = pqStore.Manifest;
                syncRoot = root;
                sourceLabel = label;
                break;
            }

            default:
                throw new ArgumentException($"Unsupported mount command '{mountCmd}'.");
        }

        try
        {
            var policyDecision = HydrationPolicyChoice.Resolve(
                GetStringOption(args, "--policy", HydrationPolicyChoice.AutoOptionValue),
                AlignmentFilterProbe.IsRunning(),
                HasFlag(args, HydrationPolicyChoice.UnsafeOnDemandFlag));
            var policy = ToCfPolicy(policyDecision.Policy);
            if (policyDecision.Warning is not null)
            {
                Console.Error.WriteLine($"Warning: {policyDecision.Warning}");
            }
            else if (policyDecision.Automatic)
            {
                Console.WriteLine($"Using --policy {policyDecision.Policy.ToString().ToLowerInvariant()} ({policyDecision.Reason}).");
            }
            var mode = ParseHydrateMode(GetStringOption(args, "--hydrate-mode", "range"));
            int workers = GetIntOption(args, "--workers", 16);
            bool lazyTree = HasFlag(args, "--lazy-tree");
            bool validateData = HasFlag(args, "--validate-data");
            bool forceStreaming = HasFlag(args, "--force-streaming");
            bool streamingAllowed = forceStreaming || HasFlag(args, "--streaming");
            var defender = new DefenderScanWatch(() => DefenderProbe.Check(syncRoot));
            if (DefenderScanAdvice.MountWarning(defender.State, streamingAllowed, forceStreaming, policyDecision) is string defenderWarning)
            {
                Console.Error.WriteLine($"Warning: {defenderWarning}");
            }
            bool traceTiming = HasFlag(args, "--trace-timing");
            bool verbose = HasFlag(args, "--verbose");
            bool useDedicatedWorkers = HasFlag(args, "--dedicated-workers") ||
                string.Equals(GetStringOption(args, "--http-client", "raw"), "raw", StringComparison.OrdinalIgnoreCase);
            bool useTui = allowTui && HasFlag(args, "--tui");
            HopTimingTracker? timingTracker = traceTiming ? new HopTimingTracker() : null;

            IBlobStore activeBackend = rawBackend;
            double maxMbps = GetDoubleOption(args, "--max-mbps", 0);
            if (maxMbps > 0)
            {
                activeBackend = new RateLimitedBlobStore(activeBackend, maxMbps);
                Console.WriteLine($"Enabled upstream bandwidth cap ({maxMbps:0.##} MB/s).");
            }
            SparseNvmeCacheBlobStore? cache = null;
            AdaptivePrefetchBlobStore? prefetcher = null;

            string? cacheDir = FindOptionValue(args, "--cache-dir");
            if (!string.IsNullOrWhiteSpace(cacheDir))
            {
                double maxGb = GetDoubleOption(args, "--cache-max-gb", 0);
                long maxBytes = maxGb > 0
                    ? Math.Max(SparseNvmeCacheBlobStore.BlockSize, (long)(maxGb * 1024.0 * 1024.0 * 1024.0))
                    : Math.Max(1, GetIntOption(args, "--cache-max-mb", 1024)) * 1024L * 1024L;
                bool enableDedup = HasFlag(args, "--dedup");
                cache = new SparseNvmeCacheBlobStore(activeBackend, cacheDir, maxBytes, asyncWriteBehind: true, enableDedup: enableDedup);
                activeBackend = cache;
                Console.WriteLine(enableDedup
                    ? $"Enabled persistent FastCDC deduplicating NVMe cache at '{cacheDir}' (limit={maxBytes / (1024 * 1024)} MiB)."
                    : $"Enabled persistent sparse NVMe 64 KB block cache at '{cacheDir}' (limit={maxBytes / (1024 * 1024)} MiB).");
            }

            int prefetchWindow = GetIntOption(args, "--prefetch", 0);
            if (prefetchWindow > 0)
            {
                prefetcher = new AdaptivePrefetchBlobStore(activeBackend, prefetchWindow);
                activeBackend = prefetcher;
                Console.WriteLine($"Enabled adaptive stride prefetcher (window={prefetchWindow} x 64 KB blocks).");
            }

            // Format-aware speculative prefetcher (MP4/MKV moov tail + first GOP, Parquet footer, Safetensors index)
            if (cmd is "mount-http" or "mount-hf" or "mount-s3" or "mount-gdrive")
            {
                activeBackend = new FormatAwarePrefetchBlobStore(activeBackend, manifest);
            }

            double maxLocalGb = GetDoubleOption(args, "--max-local-gb", 0);
            int maxLocalMb = GetIntOption(args, "--max-local-mb", 0);
            long quotaBytes = maxLocalGb > 0
                ? (long)(maxLocalGb * 1024.0 * 1024.0 * 1024.0)
                : maxLocalMb > 0 ? maxLocalMb * 1024L * 1024L : 0;

            QuotaEvictionWatcher? quota = quotaBytes > 0
                ? new QuotaEvictionWatcher(syncRoot, quotaBytes)
                : null;
            if (quota is not null && !useTui)
            {
                Console.WriteLine($"Enabled event-driven disk-quota dehydration on CLOSE_COMPLETION (limit={quotaBytes / (1024 * 1024)} MiB).");
            }

            LiveTuiRenderer? tuiRenderer = useTui ? new LiveTuiRenderer() : null;
            var trace = new HydrationTraceLog(
                consoleSink: (!useTui && verbose) ? Console.WriteLine : null,
                eventSink: tuiRenderer is null ? null : ev => tuiRenderer.Observe(in ev));

            var provider = new CfSyncProvider(
                syncRoot,
                activeBackend,
                trace,
                mode,
                policy,
                workers,
                lazyTree: lazyTree,
                validateData: validateData,
                onFileClosed: quota is null ? null : quota.NotifyFileClosed,
                timing: timingTracker,
                useDedicatedWorkers: useDedicatedWorkers,
                streamingAllowed: streamingAllowed,
                holdFileOpen: streamingAllowed && !forceStreaming ? () => defender.MayScan : null);
            FileSyncJournal? journal = null;
            ChangeJournalRecorder? journalRecorder = null;
            UsnBackstopTimer? usnBackstop = null;
            IDisposable? sync = null;
            string? journalDir = FindOptionValue(args, "--journal");
            if (HasFlag(args, "--sync") && (journalDir is null || startSync is null))
            {
                throw new ArgumentException(startSync is null
                    ? "--sync works with mount-s3 only for now."
                    : "--sync needs --journal DIR, where changes and sync state are kept.");
            }
            if (journalDir is not null)
            {
                // Record what changes under the sync root. With --sync, the sync engine uploads it.
                journal = FileSyncJournal.Open(Path.GetFullPath(journalDir));
                journalRecorder = new ChangeJournalRecorder(journal, provider.Changes);
                if (!useTui)
                {
                    string torn = journal.RecoveredTornBytes > 0 ? $", recovered from an interrupted write ({journal.RecoveredTornBytes} B cut)" : string.Empty;
                    Console.WriteLine($"Recording changes to the sync journal in '{journalDir}' (next LSN {journal.NextLsn}{torn}).");
                }

                PathSecurity.ValidateSyncRootPath(syncRoot);
                Directory.CreateDirectory(syncRoot); // The backstop opens it, and on a first mount it is not there yet.
                usnBackstop = UsnBackstopTimer.Start(syncRoot, Path.GetFullPath(journalDir), journal, useTui ? null : Console.WriteLine);
            }

            provider.RegisterAndPopulate(manifest);
            provider.Connect();
            if (startSync is not null && journal is not null)
            {
                try
                {
                    sync = startSync(journal, Path.GetFullPath(journalDir!), provider.Changes);
                }
                catch
                {
                    usnBackstop?.Dispose();
                    provider.Dispose();
                    journalRecorder?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    journal.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    throw;
                }
            }

            ShellMountBinding? shellBinding = ShellMountBinding.Attach(
                syncRoot,
                FindOptionValue(args, "--drive-letter"),
                FindOptionValue(args, "--icon"),
                FindOptionValue(args, "--label"));
            if (shellBinding is not null && !useTui)
            {
                string parts = string.Join(", ", new[]
                {
                    shellBinding.DriveLetter is not null ? $"drive={shellBinding.DriveLetter}" : null,
                    shellBinding.IconResource is not null ? $"icon={shellBinding.IconResource}" : null,
                    shellBinding.Label is not null ? $"label={shellBinding.Label}" : null,
                }.Where(p => p is not null));
                Console.WriteLine($"Enabled Windows Explorer shell integration ({parts}).");
            }

            LiveTuiDashboard? tui = tuiRenderer is null
                ? null
                : new LiveTuiDashboard(tuiRenderer, trace, policy.ToString(), mode.ToString(), cache);

            return new ActiveMountSession
            {
                SyncRoot = Path.GetFullPath(syncRoot),
                Kind = cmd,
                Source = sourceLabel,
                Policy = policy,
                Mode = mode,
                LazyTree = lazyTree,
                ValidateData = validateData,
                Trace = trace,
                Provider = provider,
                Cache = cache,
                Prefetcher = prefetcher,
                Quota = quota,
                Tui = tui,
                Timing = timingTracker,
                ShellBinding = shellBinding,
                OwnedBackend = ownedBackend,
                JournalRecorder = journalRecorder,
                UsnBackstop = usnBackstop,
                Journal = journal,
                Sync = sync,
            };
        }
        catch
        {
            ownedBackend?.Dispose();
            throw;
        }
    }

    private static bool ValidateMountArgCount(string cmd, string[] args)
    {
        int min = cmd == "mount-s3" || cmd == "mount-pq" ? 3 : 2;
        if (args.Length < min)
        {
            Console.Error.WriteLine($"Insufficient arguments for '{cmd}'. Run `hydrant` with no arguments for usage.");
            return false;
        }
        if (cmd == "mount-zip")
        {
            if (!Uri.TryCreate(args[0], UriKind.Absolute, out Uri? u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            {
                Console.Error.WriteLine($"Expected an http(s):// URL for mount-zip, got '{args[0]}'.");
                return false;
            }
        }
        if (cmd == "mount-http" && !File.Exists(args[0]))
        {
            if (!Uri.TryCreate(args[0], UriKind.Absolute, out Uri? u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            {
                Console.Error.WriteLine($"'{args[0]}' is neither an existing JSON manifest file nor an http(s):// URL.");
                return false;
            }
        }
        if (cmd == "mount-s3")
        {
            string ak = FindOptionValue(args, "--access-key") ?? Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID") ?? string.Empty;
            string sk = FindOptionValue(args, "--secret-key") ?? Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(ak) || string.IsNullOrWhiteSpace(sk))
            {
                Console.Error.WriteLine("Missing S3 credentials. Pass --access-key/--secret-key or set AWS_ACCESS_KEY_ID/AWS_SECRET_ACCESS_KEY.");
                return false;
            }
        }
        return true;
    }

    private static int RunControlClient(string[] args)
    {
        string action = args.Length > 0 && !args[0].StartsWith('-') ? args[0].ToLowerInvariant() : "status";
        string pipeName = GetStringOption(args, "--pipe", ControlPlaneServer.DefaultPipeName);
        return SendAndPrintIpc(new ControlRequestDto { Action = action }, pipeName);
    }

    private static int RunMountsList(string[] args)
    {
        string pipeName = GetStringOption(args, "--pipe", ControlPlaneServer.DefaultPipeName);
        bool asJson = HasFlag(args, "--json");
        try
        {
            string reply = ControlPlaneServer.SendRequestAsync(new ControlRequestDto { Action = "mounts" }, pipeName).GetAwaiter().GetResult();
            if (asJson)
            {
                Console.WriteLine(reply);
                return 0;
            }
            DaemonStatusDto? dto = JsonSerializer.Deserialize(reply, ControlPlaneJsonContext.Default.DaemonStatusDto);
            if (dto is null)
            {
                Console.WriteLine(reply);
                return 0;
            }
            Console.WriteLine($"Hydrant {dto.Version} daemon (uptime={dto.UptimeSeconds}s, activeMounts={dto.ActiveMountCount}):");
            foreach (MountSummaryDto m in dto.Mounts)
            {
                string drivePart = string.IsNullOrEmpty(m.DriveLetter) ? string.Empty : $"  drive={m.DriveLetter}";
                string labelPart = string.IsNullOrEmpty(m.Label) ? string.Empty : $"  label={m.Label}";
                Console.WriteLine($"  {m.SyncRoot}{drivePart}{labelPart}  [{m.Kind}]  src={m.Source}  xfer={m.TransferredBytes:N0}B  cacheHits={m.CacheHits}  evictions={m.QuotaEvictions}");
            }
            return 0;
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine($"No running Hydrant daemon answered on '\\\\.\\pipe\\{pipeName}'.");
            return 1;
        }
    }

    private static int RunMountAdd(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: hydrant mount-add <mountCommand> <args...> [--pipe hydrant-ctl]");
            return 1;
        }
        string pipeName = GetStringOption(args, "--pipe", ControlPlaneServer.DefaultPipeName);
        string[] forwarded = StripPipeOption(args);
        return SendAndPrintIpc(new ControlRequestDto { Action = "mount-add", Args = forwarded }, pipeName);
    }

    private static int RunMountRemove(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: hydrant mount-remove <syncRootPath> [--unmount] [--pipe hydrant-ctl]");
            return 1;
        }
        string pipeName = GetStringOption(args, "--pipe", ControlPlaneServer.DefaultPipeName);
        bool unregister = HasFlag(args, "--unmount");
        return SendAndPrintIpc(new ControlRequestDto { Action = "mount-remove", SyncRoot = args[0], Unregister = unregister }, pipeName);
    }

    private static int SendAndPrintIpc(ControlRequestDto req, string pipeName)
    {
        try
        {
            string reply = ControlPlaneServer.SendRequestAsync(req, pipeName).GetAwaiter().GetResult();
            Console.WriteLine(reply);
            if (reply.Contains("\"ok\":false", StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }
            return 0;
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine($"No running Hydrant daemon answered on '\\\\.\\pipe\\{pipeName}'.");
            return 1;
        }
    }

    private static string[] StripPipeOption(string[] args)
    {
        var list = new List<string>(args.Length);
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--pipe", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }
            list.Add(args[i]);
        }
        return list.ToArray();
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

    private static CF_HYDRATION_POLICY_PRIMARY ToCfPolicy(HydrationPolicyKind kind) => kind switch
    {
        HydrationPolicyKind.Partial => CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_PARTIAL,
        HydrationPolicyKind.Progressive => CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_PROGRESSIVE,
        _ => CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL,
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
            Console.Error.WriteLine("Usage: hydrant status <path> [--ranges]");
            return 1;
        }
        PlaceholderInspector.PrintStatus(args[0], includeRanges: HasFlag(args, "--ranges"));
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
