using System.Collections.Concurrent;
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
internal sealed class CfSyncProvider : ICfCallbackSink, IDisposable
{
    // Stable provider GUID for Hydrant
    public static readonly Guid ProviderId = new("7B6C82D4-93A5-4F2B-9E11-48F2D6B8011A");
    public const string ProviderName = "Hydrant";
    public const string ProviderVersion = "0.1.0";

    private readonly string _syncRootPath;
    private readonly ContentAddressedStore _store;
    private readonly IBlobStore _blobStore;
    private readonly Win32CfExecutor _executor;
    private readonly HydrationTraceLog _trace;
    private readonly HydrateMode _hydrateMode;
    private readonly CF_HYDRATION_POLICY_PRIMARY _policy;
    private readonly ConcurrentDictionary<string, string> _shaToPath = new(StringComparer.OrdinalIgnoreCase);

    private GCHandle _selfHandle;
    private long _connectionKey;
    private bool _connected;

    public CfSyncProvider(
        string syncRootPath,
        ContentAddressedStore store,
        IBlobStore blobStore,
        HydrationTraceLog trace,
        HydrateMode hydrateMode,
        CF_HYDRATION_POLICY_PRIMARY policy)
    {
        _syncRootPath = Path.GetFullPath(syncRootPath);
        _store = store;
        _blobStore = blobStore;
        _executor = new Win32CfExecutor();
        _trace = trace;
        _hydrateMode = hydrateMode;
        _policy = policy;
    }

    public unsafe void RegisterAndPopulate(StoreManifest manifest, bool skipExisting = true)
    {
        Directory.CreateDirectory(_syncRootPath);

        string idText = $"hydrant:{_syncRootPath}";
        byte[] syncRootId = System.Text.Encoding.UTF8.GetBytes(idText);

        fixed (char* namePtr = ProviderName)
        fixed (char* verPtr = ProviderVersion)
        fixed (byte* idPtr = syncRootId)
        {
            var reg = new CF_SYNC_REGISTRATION
            {
                StructSize = (uint)sizeof(CF_SYNC_REGISTRATION),
                ProviderName = namePtr,
                ProviderVersion = verPtr,
                SyncRootIdentity = idPtr,
                SyncRootIdentityLength = (uint)syncRootId.Length,
                FileIdentity = null,
                FileIdentityLength = 0,
                ProviderId = ProviderId,
            };

            var policies = new CF_SYNC_POLICIES
            {
                StructSize = (uint)sizeof(CF_SYNC_POLICIES),
                Hydration = new CF_HYDRATION_POLICY
                {
                    Primary = _policy,
                    Modifier = CF_HYDRATION_POLICY_MODIFIER.CF_HYDRATION_POLICY_MODIFIER_AUTO_DEHYDRATION_ALLOWED,
                },
                Population = new CF_POPULATION_POLICY
                {
                    Primary = CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_ALWAYS_FULL,
                    Modifier = CF_POPULATION_POLICY_MODIFIER.CF_POPULATION_POLICY_MODIFIER_NONE,
                },
                InSync = CF_INSYNC_POLICY.CF_INSYNC_POLICY_TRACK_FILE_LAST_WRITE_TIME,
                HardLink = CF_HARDLINK_POLICY.CF_HARDLINK_POLICY_NONE,
                PlaceholderManagement = CF_PLACEHOLDER_MANAGEMENT_POLICY.CF_PLACEHOLDER_MANAGEMENT_POLICY_DEFAULT,
            };

            CF_REGISTER_FLAGS flags =
                CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT |
                CF_REGISTER_FLAGS.CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT;

            int hr = CfNative.CfRegisterSyncRoot(_syncRootPath, &reg, &policies, flags);
            if (hr < 0)
            {
                // Retry with UPDATE flag if already registered.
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

        // Index sha -> path for readable logs and create placeholders grouped by parent directory.
        var byDir = new Dictionary<string, List<StoreManifestEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Files)
        {
            _shaToPath.TryAdd(entry.Sha256Hex, entry.RelativePath);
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
        const uint FileAttributeNormal = 0x80;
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
        _selfHandle = GCHandle.Alloc(this);
        var callbacks = stackalloc CF_CALLBACK_REGISTRATION[4];
        callbacks[0] = new CF_CALLBACK_REGISTRATION
        {
            Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA,
            Callback = CfCallbackBridge.FetchDataPtr,
        };
        callbacks[1] = new CF_CALLBACK_REGISTRATION
        {
            Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA,
            Callback = CfCallbackBridge.CancelFetchDataPtr,
        };
        callbacks[2] = new CF_CALLBACK_REGISTRATION
        {
            Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DEHYDRATE,
            Callback = CfCallbackBridge.DehydratePtr,
        };
        callbacks[3] = CF_CALLBACK_REGISTRATION.End;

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

    public unsafe void OnFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_FETCH_DATA parameters)
    {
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
            (nint)info.CorrelationVector,
            info.FileSize,
            path,
            shaHex,
            pid,
            info.PriorityHint);

        long length = info.FileSize;
        long reqOffset = parameters.RequiredFileOffset;
        long reqLength = parameters.RequiredLength;
        if (_hydrateMode == HydrateMode.WholeFile)
        {
            _ = Task.Run(() => DispatchWholeFileBaselineAsync(ctx, shaHex, length, reqOffset, reqLength));
        }
        else
        {
            _ = Task.Run(() => DispatchRangeFetchAsync(ctx, shaHex, length, reqOffset, reqLength));
        }
    }

    private async Task DispatchRangeFetchAsync(
        TransferContext ctx,
        string shaHex,
        long fileSize,
        long reqOffset,
        long reqLength)
    {
        ByteRange rawReq = ByteRange.FromOffsetLength(reqOffset, reqLength == RangeMath.CfEof ? Math.Max(0, fileSize - reqOffset) : reqLength);
        ByteRange aligned = RangeMath.AlignRequiredRange(reqOffset, reqLength, fileSize);
        _trace.Record(new HydrationEvent(
            DateTimeOffset.UtcNow,
            HydrationEventKind.FetchRequested,
            ctx.RelativePath,
            ctx.TransferKey,
            rawReq,
            aligned,
            ctx.ProcessId,
            0,
            CloudStatus.STATUS_SUCCESS));

        if (aligned.IsEmpty)
        {
            if (fileSize == 0)
            {
                _executor.TransferData(ctx, 0, ReadOnlyMemory<byte>.Empty);
            }
            return;
        }

        foreach (ByteRange chunk in RangeMath.PlanChunks(aligned, fileSize))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                byte[] data = await _blobStore.ReadRangeAsync(shaHex, chunk.Start, (int)chunk.Length, CancellationToken.None)
                    .ConfigureAwait(false);
                int hr = _executor.TransferData(ctx, chunk.Start, data);
                sw.Stop();
                _trace.Record(new HydrationEvent(
                    DateTimeOffset.UtcNow,
                    hr >= 0 ? HydrationEventKind.Transferred : HydrationEventKind.TransferFailed,
                    ctx.RelativePath,
                    ctx.TransferKey,
                    rawReq,
                    new ByteRange(chunk.Start, chunk.Start + data.Length),
                    ctx.ProcessId,
                    sw.Elapsed.TotalMilliseconds,
                    hr >= 0 ? CloudStatus.STATUS_SUCCESS : hr));
                if (hr < 0)
                {
                    break;
                }
            }
            catch (CloudStoreException ex)
            {
                sw.Stop();
                _executor.FailTransfer(ctx, chunk.Start, chunk.Length, ex.CloudStatusCode);
                _trace.Record(new HydrationEvent(
                    DateTimeOffset.UtcNow,
                    HydrationEventKind.TransferFailed,
                    ctx.RelativePath,
                    ctx.TransferKey,
                    rawReq,
                    chunk,
                    ctx.ProcessId,
                    sw.Elapsed.TotalMilliseconds,
                    ex.CloudStatusCode,
                    ex.Message));
                break;
            }
        }
    }

    private async Task DispatchWholeFileBaselineAsync(
        TransferContext ctx,
        string shaHex,
        long length,
        long reqOffset,
        long reqLength)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            byte[] data = await _blobStore.ReadRangeAsync(shaHex, 0, (int)length, CancellationToken.None)
                .ConfigureAwait(false);
            int hr = _executor.TransferData(ctx, 0, data);
            sw.Stop();
            _trace.Record(new HydrationEvent(
                DateTimeOffset.UtcNow,
                hr >= 0 ? HydrationEventKind.WholeFileFallback : HydrationEventKind.TransferFailed,
                ctx.RelativePath,
                ctx.TransferKey,
                ByteRange.FromOffsetLength(reqOffset, reqLength),
                ByteRange.FromOffsetLength(0, data.Length),
                ctx.ProcessId,
                sw.Elapsed.TotalMilliseconds,
                hr >= 0 ? CloudStatus.STATUS_SUCCESS : hr));
        }
        catch (CloudStoreException ex)
        {
            _executor.FailTransfer(ctx, 0, length, ex.CloudStatusCode);
        }
    }

    public void OnCancelFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_CANCEL parameters)
    {
        // Wired in Commit 4 with HydrationCoordinator IntervalSet.
    }

    public void OnDehydrate(in CF_CALLBACK_INFO info, in CF_CALLBACK_DEHYDRATE parameters)
    {
        Win32CfExecutor.AckDehydrate(in info, CloudStatus.STATUS_SUCCESS);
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
        if (_selfHandle.IsAllocated)
        {
            _selfHandle.Free();
        }
    }
}
