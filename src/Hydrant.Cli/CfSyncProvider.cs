using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Hydrant.Core;
using Hydrant.Interop;

namespace Hydrant.Cli;

internal enum HydrateMode
{
    Range,
    WholeFile,
}

[SupportedOSPlatform("windows10.0.16299")]
internal sealed class CfSyncProvider : ICfCallbackSink, IVfsHost
{
    // Stable provider GUID for Hydrant
    public static readonly Guid ProviderId = new("7B6C82D4-93A5-4F2B-9E11-48F2D6B8011A");
    public const string ProviderName = "Hydrant";
    public const string ProviderVersion = "0.8.0";

    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeNormal = 0x80;
    private const int PlaceholderTransferBatchSize = 1024;

    private readonly string _syncRootPath;
    private readonly IBlobStore _blobStore;
    private readonly Win32CfExecutor _executor;
    private readonly HydrationTraceLog _trace;
    private readonly HydrateMode _hydrateMode;
    private readonly CF_HYDRATION_POLICY_PRIMARY _policy;
    private readonly bool _lazyTreeEnabled;
    private readonly bool _validateDataEnabled;
    private readonly bool _streamingAllowed;
    private readonly Action? _onFileClosed;
    private readonly HopTimingTracker? _timing;
    private readonly HydrationCoordinator _coordinator;
    private readonly DataValidationVerifier _verifier;
    private readonly ConcurrentDictionary<string, string> _shaToPath = new(StringComparer.OrdinalIgnoreCase);

    private LazyTreeIndex? _lazyTree;
    private long _lazyDirectoriesPopulated;
    private long _lazyPlaceholdersTransferred;
    private GCHandle _selfHandle;
    private long _connectionKey;
    private bool _connected;

    private readonly ChangeFeed _changes = new();

    public string RootPath => _syncRootPath;

    public IChangeFeed Changes => _changes;

    public long LazyDirectoriesPopulated => Interlocked.Read(ref _lazyDirectoriesPopulated);
    public long LazyPlaceholdersTransferred => Interlocked.Read(ref _lazyPlaceholdersTransferred);
    public DataValidationVerifier Verifier => _verifier;

    public CfSyncProvider(
        string syncRootPath,
        IBlobStore blobStore,
        HydrationTraceLog trace,
        HydrateMode hydrateMode,
        CF_HYDRATION_POLICY_PRIMARY policy,
        int workers = 16,
        bool lazyTree = false,
        bool validateData = false,
        Action? onFileClosed = null,
        HopTimingTracker? timing = null,
        bool useDedicatedWorkers = false,
        bool streamingAllowed = false)
    {
        _syncRootPath = Path.GetFullPath(syncRootPath);
        _blobStore = blobStore;
        _executor = new Win32CfExecutor();
        _trace = trace;
        _hydrateMode = hydrateMode;
        _policy = policy;
        _lazyTreeEnabled = lazyTree;
        _validateDataEnabled = validateData;
        _streamingAllowed = streamingAllowed;
        _onFileClosed = onFileClosed;
        _timing = timing;
        _verifier = new DataValidationVerifier(_blobStore);
        _coordinator = new HydrationCoordinator(
            _blobStore,
            _executor,
            _trace,
            maxConcurrency: workers,
            wholeFileBaseline: _hydrateMode == HydrateMode.WholeFile,
            timing: _timing,
            maxSequentialChunkSize: HydrationCoordinator.DefaultMaxSequentialChunkSize,
            pipelineDepth: HydrationCoordinator.DefaultPipelineDepth,
            useDedicatedWorkers: useDedicatedWorkers,
            // Mounts that keep data on disk pay the disk's cost on every transfer, so let sequential
            // readers move up to 4 MiB per transfer. --streaming keeps nothing on disk and is left as is.
            sequentialReadAhead: !streamingAllowed);
    }

    public unsafe void RegisterAndPopulate(StoreManifest manifest, bool skipExisting = true)
    {
        PathSecurity.ValidateSyncRootPath(_syncRootPath);
        if (Directory.Exists(_syncRootPath))
        {
            FileAttributes attrs = File.GetAttributes(_syncRootPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                // Allow re-registering an existing Cloud Files sync root, but block NTFS symlinks/junctions
                nint find = Kernel32Native.FindFirstFileW(_syncRootPath, out WIN32_FIND_DATAW fd);
                if (find != Kernel32Native.InvalidHandleValue)
                {
                    Kernel32Native.FindClose(find);
                    bool isCloudTag = (fd.dwReserved0 & ~Kernel32Native.IO_REPARSE_TAG_CLOUD_MASK) == (Kernel32Native.IO_REPARSE_TAG_CLOUD & ~Kernel32Native.IO_REPARSE_TAG_CLOUD_MASK);
                    if (!isCloudTag)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to register sync root on non-cloud reparse point '{_syncRootPath}' (tag=0x{fd.dwReserved0:X8}).");
                    }
                }
            }
        }

        Directory.CreateDirectory(_syncRootPath);

        string idText = $"hydrant:{_syncRootPath}";
        byte[] syncRootId = System.Text.Encoding.UTF8.GetBytes(idText);
        byte[] rootDirId = _lazyTreeEnabled ? LazyTreeIndex.EncodeDirectoryIdentity(string.Empty) : [];

        fixed (char* namePtr = ProviderName)
        fixed (char* verPtr = ProviderVersion)
        fixed (byte* idPtr = syncRootId)
        fixed (byte* rootFileIdPtr = rootDirId)
        {
            var reg = new CF_SYNC_REGISTRATION
            {
                StructSize = (uint)sizeof(CF_SYNC_REGISTRATION),
                ProviderName = namePtr,
                ProviderVersion = verPtr,
                SyncRootIdentity = idPtr,
                SyncRootIdentityLength = (uint)syncRootId.Length,
                FileIdentity = _lazyTreeEnabled ? rootFileIdPtr : null,
                FileIdentityLength = _lazyTreeEnabled ? (uint)rootDirId.Length : 0,
                ProviderId = ProviderId,
            };

            CF_HYDRATION_POLICY_MODIFIER hydrationMod =
                CF_HYDRATION_POLICY_MODIFIER.CF_HYDRATION_POLICY_MODIFIER_AUTO_DEHYDRATION_ALLOWED;
            if (_validateDataEnabled)
            {
                hydrationMod |= CF_HYDRATION_POLICY_MODIFIER.CF_HYDRATION_POLICY_MODIFIER_VALIDATION_REQUIRED;
            }
            if (_streamingAllowed)
            {
                hydrationMod |= CF_HYDRATION_POLICY_MODIFIER.CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED;
            }

            var policies = new CF_SYNC_POLICIES
            {
                StructSize = (uint)sizeof(CF_SYNC_POLICIES),
                Hydration = new CF_HYDRATION_POLICY
                {
                    Primary = _policy,
                    Modifier = hydrationMod,
                },
                Population = new CF_POPULATION_POLICY
                {
                    Primary = _lazyTreeEnabled
                        ? CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_FULL
                        : CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_ALWAYS_FULL,
                    Modifier = CF_POPULATION_POLICY_MODIFIER.CF_POPULATION_POLICY_MODIFIER_NONE,
                },
                InSync = CF_INSYNC_POLICY.CF_INSYNC_POLICY_TRACK_FILE_LAST_WRITE_TIME,
                HardLink = CF_HARDLINK_POLICY.CF_HARDLINK_POLICY_NONE,
                PlaceholderManagement = CF_PLACEHOLDER_MANAGEMENT_POLICY.CF_PLACEHOLDER_MANAGEMENT_POLICY_DEFAULT,
            };

            CF_REGISTER_FLAGS flags = _lazyTreeEnabled
                ? CF_REGISTER_FLAGS.CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT
                : CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT |
                  CF_REGISTER_FLAGS.CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT;

            int hr = CfNative.CfRegisterSyncRoot(_syncRootPath, &reg, &policies, flags);
            if (hr < 0)
            {
                int updateHr = CfNative.CfRegisterSyncRoot(
                    _syncRootPath,
                    &reg,
                    &policies,
                    flags | CF_REGISTER_FLAGS.CF_REGISTER_FLAG_UPDATE);
                if (updateHr < 0)
                {
                    throw new InvalidOperationException(
                        $"CfRegisterSyncRoot failed (initial=0x{unchecked((uint)hr):X8}, update=0x{unchecked((uint)updateHr):X8}). Ensure target is on NTFS with cldflt.sys enabled.");
                }
            }
        }

        foreach (var entry in manifest.Files)
        {
            _shaToPath.TryAdd(entry.Sha256Hex, entry.RelativePath);
        }

        // Connect callbacks BEFORE creating placeholders on disk so any reader that opens
        // a file the microsecond it appears never stalls waiting for CfConnectSyncRoot.
        if (_lazyTreeEnabled)
        {
            _lazyTree = LazyTreeIndex.Build(manifest);
            Connect();
            Console.WriteLine(
                $"Registered lazy-tree sync root '{_syncRootPath}' (policy={_policy}, mode={_hydrateMode}); " +
                $"indexed {_lazyTree.TotalFiles:N0} file(s) across {_lazyTree.TotalDirectories:N0} virtual folder(s) (0 placeholders created upfront).");
            return;
        }

        Connect();

        var byDir = new Dictionary<string, List<StoreManifestEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Files)
        {
            string normalized = entry.RelativePath.Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.Combine(_syncRootPath, normalized);
            string dir = Path.GetDirectoryName(fullPath) ?? _syncRootPath;
            if (!byDir.TryGetValue(dir, out var list))
            {
                list = [];
                byDir[dir] = list;
            }
            list.Add(entry);
        }

        int created = 0;
        foreach (var (dir, entries) in byDir.OrderBy(k => k.Key.Length))
        {
            Directory.CreateDirectory(dir);
            var batch = new List<StoreManifestEntry>(entries.Count);
            foreach (var e in entries)
            {
                string fileName = Path.GetFileName(e.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                string fullPath = Path.Combine(dir, fileName);
                if (skipExisting && File.Exists(fullPath))
                {
                    continue;
                }
                batch.Add(e);
            }

            if (batch.Count == 0)
            {
                continue;
            }

            created += CreatePlaceholderBatch(dir, batch);
        }

        Console.WriteLine($"Registered sync root '{_syncRootPath}' (policy={_policy}, mode={_hydrateMode}); created {created} placeholders ({manifest.Files.Count} total in manifest).");
    }

    private static unsafe int CreatePlaceholderBatch(string baseDir, List<StoreManifestEntry> entries)
    {
        int count = entries.Count;
        var infos = new CF_PLACEHOLDER_CREATE_INFO[count];
        var nameHandles = new GCHandle[count];
        var idHandles = new GCHandle[count];

        try
        {
            for (int i = 0; i < count; i++)
            {
                var entry = entries[i];
                string fileName = Path.GetFileName(entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                byte[] shaBytes = Convert.FromHexString(entry.Sha256Hex);
                byte[] idBlob = FileIdentityCodec.Encode(entry.Size, shaBytes);

                nameHandles[i] = GCHandle.Alloc(fileName, GCHandleType.Pinned);
                idHandles[i] = GCHandle.Alloc(idBlob, GCHandleType.Pinned);

                long fileTime = new DateTime(entry.LastWriteUtcTicks, DateTimeKind.Utc).ToFileTimeUtc();
                infos[i] = new CF_PLACEHOLDER_CREATE_INFO
                {
                    RelativeFileName = (char*)nameHandles[i].AddrOfPinnedObject(),
                    FsMetadata = new CF_FS_METADATA
                    {
                        BasicInfo = new FILE_BASIC_INFO
                        {
                            CreationTime = fileTime,
                            LastAccessTime = fileTime,
                            LastWriteTime = fileTime,
                            ChangeTime = fileTime,
                            FileAttributes = FileAttributeNormal,
                        },
                        FileSize = entry.Size,
                    },
                    FileIdentity = (void*)idHandles[i].AddrOfPinnedObject(),
                    FileIdentityLength = (uint)idBlob.Length,
                    Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC |
                            CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_SUPERSEDE,
                };
            }

            fixed (CF_PLACEHOLDER_CREATE_INFO* infosPtr = infos)
            {
                int hr = CfNative.CfCreatePlaceholders(
                    baseDir,
                    infosPtr,
                    (uint)count,
                    CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE,
                    out uint processed);
                if (hr < 0)
                {
                    Console.Error.WriteLine($"Warning: CfCreatePlaceholders in '{baseDir}' returned 0x{unchecked((uint)hr):X8} (processed {processed}/{count})");
                }
                return (int)processed;
            }
        }
        finally
        {
            for (int i = 0; i < count; i++)
            {
                if (nameHandles[i].IsAllocated) nameHandles[i].Free();
                if (idHandles[i].IsAllocated) idHandles[i].Free();
            }
        }
    }

    public unsafe void Connect()
    {
        if (_connected)
        {
            return;
        }
        _selfHandle = GCHandle.Alloc(this);
        var callbacks = stackalloc CF_CALLBACK_REGISTRATION[12];
        int idx = 0;
        callbacks[idx++] = new CF_CALLBACK_REGISTRATION
        {
            Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA,
            Callback = CfCallbackBridge.FetchDataPtr,
        };
        callbacks[idx++] = new CF_CALLBACK_REGISTRATION
        {
            Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA,
            Callback = CfCallbackBridge.CancelFetchDataPtr,
        };
        callbacks[idx++] = new CF_CALLBACK_REGISTRATION
        {
            Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DEHYDRATE,
            Callback = CfCallbackBridge.DehydratePtr,
        };
        if (_validateDataEnabled)
        {
            callbacks[idx++] = new CF_CALLBACK_REGISTRATION
            {
                Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_VALIDATE_DATA,
                Callback = CfCallbackBridge.ValidateDataPtr,
            };
        }
        if (_onFileClosed is not null || _changes.HasSubscribers)
        {
            callbacks[idx++] = new CF_CALLBACK_REGISTRATION
            {
                Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION,
                Callback = CfCallbackBridge.CloseCompletionPtr,
            };
        }
        if (_changes.HasSubscribers)
        {
            callbacks[idx++] = new CF_CALLBACK_REGISTRATION
            {
                Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_RENAME_COMPLETION,
                Callback = CfCallbackBridge.RenameCompletionPtr,
            };
        }
        if (_lazyTreeEnabled)
        {
            callbacks[idx++] = new CF_CALLBACK_REGISTRATION
            {
                Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS,
                Callback = CfCallbackBridge.FetchPlaceholdersPtr,
            };
            callbacks[idx++] = new CF_CALLBACK_REGISTRATION
            {
                Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_PLACEHOLDERS,
                Callback = CfCallbackBridge.CancelFetchPlaceholdersPtr,
            };
        }
        callbacks[idx] = CF_CALLBACK_REGISTRATION.End;

        CF_CONNECT_FLAGS connectFlags =
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH |
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO |
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_BLOCK_SELF_IMPLICIT_HYDRATION;

        int hr = CfNative.CfConnectSyncRoot(
            _syncRootPath,
            callbacks,
            (void*)GCHandle.ToIntPtr(_selfHandle),
            connectFlags,
            out _connectionKey);
        if (hr < 0)
        {
            _selfHandle.Free();
            throw new InvalidOperationException($"CfConnectSyncRoot failed: 0x{unchecked((uint)hr):X8}");
        }

        _connected = true;
    }

    public unsafe void OnFetchPlaceholders(in CF_CALLBACK_INFO info, in CF_CALLBACK_FETCH_PLACEHOLDERS parameters)
    {
        if (_lazyTree is null)
        {
            Win32CfExecutor.TransferPlaceholders(
                in info,
                null,
                0,
                0,
                CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION,
                CloudStatus.STATUS_SUCCESS,
                out _);
            return;
        }

        string relDir = string.Empty;
        bool resolved = false;
        if (info.FileIdentity != null && info.FileIdentityLength > 0)
        {
            var span = new ReadOnlySpan<byte>(info.FileIdentity, (int)info.FileIdentityLength);
            resolved = LazyTreeIndex.TryDecodeDirectoryIdentity(span, out relDir);
        }

        if (!resolved)
        {
            string? volDos = info.VolumeDosName != null ? Marshal.PtrToStringUni((nint)info.VolumeDosName) : null;
            string? normPath = info.NormalizedPath != null ? Marshal.PtrToStringUni((nint)info.NormalizedPath) : null;
            resolved = LazyTreeIndex.TryResolveRelativeDirectory(_syncRootPath, volDos, normPath, out relDir);
        }

        if (!resolved || !_lazyTree.TryGetDirectory(relDir, out VirtualDirectoryNode node))
        {
            Win32CfExecutor.TransferPlaceholders(
                in info,
                null,
                0,
                0,
                CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION,
                CloudStatus.STATUS_SUCCESS,
                out _);
            return;
        }

        int dirCount = node.Directories.Count;
        int fileCount = node.Files.Count;
        int total = dirCount + fileCount;
        Interlocked.Increment(ref _lazyDirectoriesPopulated);

        if (total == 0)
        {
            Win32CfExecutor.TransferPlaceholders(
                in info,
                null,
                0,
                0,
                CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION,
                CloudStatus.STATUS_SUCCESS,
                out _);
            return;
        }

        long nowFt = DateTime.UtcNow.ToFileTimeUtc();
        for (int start = 0; start < total; start += PlaceholderTransferBatchSize)
        {
            int count = Math.Min(PlaceholderTransferBatchSize, total - start);
            bool isFinalBatch = (start + count) >= total;
            var infos = new CF_PLACEHOLDER_CREATE_INFO[count];
            var nameHandles = new GCHandle[count];
            var idHandles = new GCHandle[count];

            try
            {
                for (int i = 0; i < count; i++)
                {
                    int globalIdx = start + i;
                    if (globalIdx < dirCount)
                    {
                        VirtualChildDirectory childDir = node.Directories[globalIdx];
                        byte[] dirId = LazyTreeIndex.EncodeDirectoryIdentity(childDir.RelativePath);
                        nameHandles[i] = GCHandle.Alloc(childDir.Name, GCHandleType.Pinned);
                        idHandles[i] = GCHandle.Alloc(dirId, GCHandleType.Pinned);

                        infos[i] = new CF_PLACEHOLDER_CREATE_INFO
                        {
                            RelativeFileName = (char*)nameHandles[i].AddrOfPinnedObject(),
                            FsMetadata = new CF_FS_METADATA
                            {
                                BasicInfo = new FILE_BASIC_INFO
                                {
                                    CreationTime = nowFt,
                                    LastAccessTime = nowFt,
                                    LastWriteTime = nowFt,
                                    ChangeTime = nowFt,
                                    FileAttributes = FileAttributeDirectory,
                                },
                                FileSize = 0,
                            },
                            FileIdentity = (void*)idHandles[i].AddrOfPinnedObject(),
                            FileIdentityLength = (uint)dirId.Length,
                            // Leave DISABLE_ON_DEMAND_POPULATION unset so child folders populate lazily when entered.
                            Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC,
                        };
                    }
                    else
                    {
                        StoreManifestEntry entry = node.Files[globalIdx - dirCount];
                        string fileName = Path.GetFileName(entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                        byte[] shaBytes = Convert.FromHexString(entry.Sha256Hex);
                        byte[] idBlob = FileIdentityCodec.Encode(entry.Size, shaBytes);
                        long fileTime = entry.LastWriteUtcTicks > 0
                            ? new DateTime(entry.LastWriteUtcTicks, DateTimeKind.Utc).ToFileTimeUtc()
                            : nowFt;

                        nameHandles[i] = GCHandle.Alloc(fileName, GCHandleType.Pinned);
                        idHandles[i] = GCHandle.Alloc(idBlob, GCHandleType.Pinned);

                        infos[i] = new CF_PLACEHOLDER_CREATE_INFO
                        {
                            RelativeFileName = (char*)nameHandles[i].AddrOfPinnedObject(),
                            FsMetadata = new CF_FS_METADATA
                            {
                                BasicInfo = new FILE_BASIC_INFO
                                {
                                    CreationTime = fileTime,
                                    LastAccessTime = fileTime,
                                    LastWriteTime = fileTime,
                                    ChangeTime = fileTime,
                                    FileAttributes = FileAttributeNormal,
                                },
                                FileSize = entry.Size,
                            },
                            FileIdentity = (void*)idHandles[i].AddrOfPinnedObject(),
                            FileIdentityLength = (uint)idBlob.Length,
                            Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC,
                        };
                    }
                }

                CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS opFlags = isFinalBatch
                    ? CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION
                    : CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_NONE;

                fixed (CF_PLACEHOLDER_CREATE_INFO* infosPtr = infos)
                {
                    int hr = Win32CfExecutor.TransferPlaceholders(
                        in info,
                        infosPtr,
                        (uint)count,
                        total,
                        opFlags,
                        CloudStatus.STATUS_SUCCESS,
                        out uint processed);
                    Interlocked.Add(ref _lazyPlaceholdersTransferred, processed);
                    if (hr < 0)
                    {
                        Console.Error.WriteLine($"Warning: TransferPlaceholders for '{relDir}' returned 0x{unchecked((uint)hr):X8} (processed {processed}/{count})");
                        break;
                    }
                }
            }
            finally
            {
                for (int i = 0; i < count; i++)
                {
                    if (nameHandles[i].IsAllocated) nameHandles[i].Free();
                    if (idHandles[i].IsAllocated) idHandles[i].Free();
                }
            }
        }
    }

    public void OnCancelFetchPlaceholders(in CF_CALLBACK_INFO info, in CF_CALLBACK_CANCEL parameters)
    {
        // Directory population is satisfied from the in-memory LazyTreeIndex synchronously without network waits.
    }

    public unsafe void OnFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_FETCH_DATA parameters)
    {
        long callbackTicks = _timing is not null ? Stopwatch.GetTimestamp() : 0;
        if (info.FileIdentity == null || info.FileIdentityLength == 0)
        {
            return;
        }

        var idSpan = new ReadOnlySpan<byte>(info.FileIdentity, (int)info.FileIdentityLength);
        if (!FileIdentityCodec.TryDecode(idSpan, out FileIdentity identity))
        {
            return;
        }

        string shaHex = identity.Sha256Hex;
        string path = _shaToPath.TryGetValue(shaHex, out var rel) ? rel : shaHex[..12];
        uint pid = info.ProcessInfo != null ? info.ProcessInfo->ProcessId : 0;

        var ctx = new TransferContext(
            info.ConnectionKey,
            info.TransferKey,
            info.RequestKey,
            0, // info.CorrelationVector is only valid during this callback; transfers run later.
            info.FileSize,
            path,
            shaHex,
            pid,
            info.PriorityHint);

        _coordinator.EnqueueFetch(new HydrationRequest(
            ctx,
            parameters.RequiredFileOffset,
            parameters.RequiredLength,
            parameters.OptionalFileOffset,
            parameters.OptionalLength,
            IsRecovery: (parameters.Flags & CF_CALLBACK_FETCH_DATA_FLAGS.CF_CALLBACK_FETCH_DATA_FLAG_RECOVERY) != 0,
            IsExplicitHydration: (parameters.Flags & CF_CALLBACK_FETCH_DATA_FLAGS.CF_CALLBACK_FETCH_DATA_FLAG_EXPLICIT_HYDRATION) != 0,
            CallbackEnteredTicks: callbackTicks));
    }

    public unsafe void OnCancelFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_CANCEL parameters)
    {
        // Pass the file's identity so a cancel can't touch another file that later got the same TransferKey.
        string? shaHex = null;
        if (info.FileIdentity != null && info.FileIdentityLength != 0 &&
            FileIdentityCodec.TryDecode(new ReadOnlySpan<byte>(info.FileIdentity, (int)info.FileIdentityLength), out FileIdentity identity))
        {
            shaHex = identity.Sha256Hex;
        }

        _coordinator.Cancel(new CancelRequest(
            info.TransferKey,
            parameters.FetchData.FileOffset,
            parameters.FetchData.Length,
            IsTimeout: (parameters.Flags & CF_CALLBACK_CANCEL_FLAGS.CF_CALLBACK_CANCEL_FLAG_IO_TIMEOUT) != 0,
            IsAborted: (parameters.Flags & CF_CALLBACK_CANCEL_FLAGS.CF_CALLBACK_CANCEL_FLAG_IO_ABORTED) != 0,
            RequestKey: info.RequestKey,
            Sha256Hex: shaHex));
    }

    public void OnDehydrate(in CF_CALLBACK_INFO info, in CF_CALLBACK_DEHYDRATE parameters)
    {
        Win32CfExecutor.AckDehydrate(in info, CloudStatus.STATUS_SUCCESS);
    }

    public unsafe void OnFileCloseCompletion(in CF_CALLBACK_INFO info, in CF_CALLBACK_CLOSE_COMPLETION parameters)
    {
        bool deleted = (parameters.Flags & CF_CALLBACK_CLOSE_COMPLETION_FLAGS.CF_CALLBACK_CLOSE_COMPLETION_FLAG_DELETED) != 0;
        if (!deleted)
        {
            _onFileClosed?.Invoke();
        }

        // Resolve the path only when something listens, so the callback stays as cheap as before.
        if (_changes.HasSubscribers)
        {
            string? volDos = info.VolumeDosName != null ? Marshal.PtrToStringUni((nint)info.VolumeDosName) : null;
            string? normPath = info.NormalizedPath != null ? Marshal.PtrToStringUni((nint)info.NormalizedPath) : null;
            if (LazyTreeIndex.TryResolveRelativeDirectory(_syncRootPath, volDos, normPath, out string rel))
            {
                _changes.Publish(new HostChange(
                    deleted ? HostChangeKind.Deleted : HostChangeKind.Closed,
                    IVfsHost.NormalizeRelativePath(rel),
                    null,
                    DateTime.UtcNow.Ticks));
            }
        }
    }

    public unsafe void OnRenameCompletion(in CF_CALLBACK_INFO info, in CF_CALLBACK_RENAME_COMPLETION parameters)
    {
        if (!_changes.HasSubscribers)
        {
            return;
        }

        // NormalizedPath is where the file is now; SourcePath is where it was. A move into or out of the
        // sync root resolves only one side: record it as the delete or the close of a new file it is to the root.
        string? volDos = info.VolumeDosName != null ? Marshal.PtrToStringUni((nint)info.VolumeDosName) : null;
        string? newPath = info.NormalizedPath != null ? Marshal.PtrToStringUni((nint)info.NormalizedPath) : null;
        string? oldPath = parameters.SourcePath != null ? Marshal.PtrToStringUni((nint)parameters.SourcePath) : null;
        bool hasOld = LazyTreeIndex.TryResolveRelativeDirectory(_syncRootPath, volDos, oldPath, out string oldRel);
        bool hasNew = LazyTreeIndex.TryResolveRelativeDirectory(_syncRootPath, volDos, newPath, out string newRel);
        long now = DateTime.UtcNow.Ticks;
        if (hasOld && hasNew)
        {
            _changes.Publish(new HostChange(HostChangeKind.Renamed, IVfsHost.NormalizeRelativePath(oldRel), IVfsHost.NormalizeRelativePath(newRel), now));
        }
        else if (hasOld)
        {
            _changes.Publish(new HostChange(HostChangeKind.Deleted, IVfsHost.NormalizeRelativePath(oldRel), null, now));
        }
        else if (hasNew)
        {
            _changes.Publish(new HostChange(HostChangeKind.Closed, IVfsHost.NormalizeRelativePath(newRel), null, now));
        }
    }

    public unsafe void OnValidateData(in CF_CALLBACK_INFO info, in CF_CALLBACK_VALIDATE_DATA parameters)
    {
        long connKey = info.ConnectionKey;
        long xferKey = info.TransferKey;
        long reqKey = info.RequestKey;
        long fileSize = info.FileSize;
        long reqOffset = parameters.RequiredFileOffset;
        long reqLength = parameters.RequiredLength;

        if (info.FileIdentity == null || info.FileIdentityLength == 0 ||
            !FileIdentityCodec.TryDecode(new ReadOnlySpan<byte>(info.FileIdentity, (int)info.FileIdentityLength), out FileIdentity identity))
        {
            Win32CfExecutor.AckData(connKey, xferKey, reqKey, reqOffset, reqLength, CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED);
            return;
        }

        _ = ValidateRangeWorkerAsync(connKey, xferKey, reqKey, fileSize, reqOffset, reqLength, identity);
    }

    private async Task ValidateRangeWorkerAsync(
        long connKey,
        long xferKey,
        long reqKey,
        long fileSize,
        long reqOffset,
        long reqLength,
        FileIdentity identity)
    {
        await Task.Yield();
        ByteRange aligned = RangeMath.AlignRequiredRange(reqOffset, reqLength, fileSize);
        if (fileSize <= 0 || aligned.IsEmpty)
        {
            Win32CfExecutor.AckData(connKey, xferKey, reqKey, reqOffset, reqLength, CloudStatus.STATUS_SUCCESS);
            return;
        }

        byte[] diskBuf = ArrayPool<byte>.Shared.Rent(DataValidationVerifier.ChunkSize);
        try
        {
            for (long pos = aligned.Start; pos < aligned.End; pos += DataValidationVerifier.ChunkSize)
            {
                int len = (int)Math.Min(DataValidationVerifier.ChunkSize, aligned.End - pos);
                int hr = Win32CfExecutor.RetrieveData(connKey, xferKey, reqKey, pos, diskBuf.AsSpan(0, len), out long got);
                if (hr < 0 || got != len)
                {
                    Win32CfExecutor.AckData(connKey, xferKey, reqKey, aligned.Start, aligned.Length, CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED);
                    return;
                }

                int status = await _verifier.VerifyHydratedRangeAsync(identity, pos, diskBuf.AsMemory(0, len)).ConfigureAwait(false);
                if (status != CloudStatus.STATUS_SUCCESS)
                {
                    Win32CfExecutor.AckData(connKey, xferKey, reqKey, aligned.Start, aligned.Length, status);
                    return;
                }
            }

            Win32CfExecutor.AckData(connKey, xferKey, reqKey, aligned.Start, aligned.Length, CloudStatus.STATUS_SUCCESS);
        }
        catch
        {
            Win32CfExecutor.AckData(connKey, xferKey, reqKey, aligned.Start, aligned.Length, CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(diskBuf);
        }
    }

    public static void Unregister(string syncRootPath)
    {
        string full = Path.GetFullPath(syncRootPath);
        int hr = CfNative.CfUnregisterSyncRoot(full);
        if (hr < 0)
        {
            throw new InvalidOperationException($"CfUnregisterSyncRoot failed: 0x{unchecked((uint)hr):X8}");
        }
    }

    public void Dispose()
    {
        if (_connected)
        {
            _connected = false;
            CfNative.CfDisconnectSyncRoot(_connectionKey);
        }
        _coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        if (_selfHandle.IsAllocated)
        {
            _selfHandle.Free();
        }
    }
}
