using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Hydrant.Core;
using Hydrant.Interop;

namespace Hydrant.Cli;

[SupportedOSPlatform("windows10.0.16299")]
internal sealed unsafe class Win32CfExecutor(string syncRootPath, Func<bool>? holdFileOpen = null) : ICfExecutor, IDisposable
{
    private const uint ShareAll =
        Kernel32Native.FILE_SHARE_READ | Kernel32Native.FILE_SHARE_WRITE | Kernel32Native.FILE_SHARE_DELETE;

    // OpenFileById needs any handle on the same volume. Opened on first use: most mounts never need it.
    private readonly Lazy<SafeFileHandle> _volumeHint = new(() => new SafeFileHandle(
        Kernel32Native.CreateFileW(
            syncRootPath,
            Kernel32Native.FILE_READ_ATTRIBUTES,
            ShareAll,
            null,
            Kernel32Native.OPEN_EXISTING,
            Kernel32Native.FILE_FLAG_BACKUP_SEMANTICS,
            0),
        ownsHandle: true));

    // On a streaming mount that Defender scans, an open that passes SECURITY_SQOS_PRESENT (every .NET FileStream
    // does) waits out the 60 s timeout even though its data arrived. It finishes at once if another handle on
    // the file is open during the transfer. That also makes cldflt.sys keep the data on disk, which would defeat
    // streaming, so only do it while Defender may be scanning. See "With Microsoft Defender on" in BENCHMARKS.md.
    private IDisposable? HoldForScan(TransferContext context) =>
        holdFileOpen is not null && holdFileOpen() ? HoldFileOpen(context) : null;

    public IDisposable? HoldFileOpen(TransferContext context)
    {
        // By file ID, not path: the file may have been renamed since the request arrived.
        if (context.FileId == 0 || _volumeHint.Value.IsInvalid)
        {
            return null;
        }
        var id = new FILE_ID_DESCRIPTOR { Size = (uint)sizeof(FILE_ID_DESCRIPTOR), FileId = context.FileId };
        var handle = new SafeFileHandle(
            Kernel32Native.OpenFileById(
                _volumeHint.Value.DangerousGetHandle(),
                &id,
                Kernel32Native.FILE_READ_ATTRIBUTES,
                ShareAll,
                null,
                0),
            ownsHandle: true);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        return handle;
    }

    public void Dispose()
    {
        if (_volumeHint.IsValueCreated)
        {
            _volumeHint.Value.Dispose();
        }
    }

    public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data)
    {
        RangeMath.ValidateTransferRange(offset, data.Length, context.FileSize);
        using IDisposable? held = HoldForScan(context);

        fixed (byte* bufferPtr = data.Span)
        {
            var opInfo = new CF_OPERATION_INFO
            {
                StructSize = (uint)sizeof(CF_OPERATION_INFO),
                Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
                ConnectionKey = context.ConnectionKey,
                TransferKey = context.TransferKey,
                // Never pass the callback's CorrelationVector here: it points into memory that is
                // only valid while the callback runs, and transfers happen later on a worker thread.
                CorrelationVector = null,
                SyncStatus = null,
                RequestKey = context.RequestKey,
            };

            var opParams = default(CF_OPERATION_PARAMETERS);
            opParams.ParamSize = CfAbi.TransferDataParamSize;
            opParams.TransferData = new CF_OPERATION_TRANSFER_DATA
            {
                Flags = CF_OPERATION_TRANSFER_DATA_FLAGS.CF_OPERATION_TRANSFER_DATA_FLAG_NONE,
                CompletionStatus = CloudStatus.STATUS_SUCCESS,
                Buffer = bufferPtr,
                Offset = offset,
                Length = data.Length,
            };

            int hr = CfNative.CfExecute(&opInfo, &opParams);
            if (hr >= 0)
            {
                MountTimeline.MarkFirstTransferDone();
            }
            return hr;
        }
    }

    public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus)
    {
        RangeMath.ValidateTransferRange(offset, length, context.FileSize);
        int normalized = CloudStatus.NormalizeFailureStatus(cloudStatus);
        using IDisposable? held = HoldForScan(context);

        var opInfo = new CF_OPERATION_INFO
        {
            StructSize = (uint)sizeof(CF_OPERATION_INFO),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
            ConnectionKey = context.ConnectionKey,
            TransferKey = context.TransferKey,
            CorrelationVector = null,
            SyncStatus = null,
            RequestKey = context.RequestKey,
        };

        var opParams = default(CF_OPERATION_PARAMETERS);
        opParams.ParamSize = CfAbi.TransferDataParamSize;
        opParams.TransferData = new CF_OPERATION_TRANSFER_DATA
        {
            Flags = CF_OPERATION_TRANSFER_DATA_FLAGS.CF_OPERATION_TRANSFER_DATA_FLAG_NONE,
            CompletionStatus = normalized,
            Buffer = null,
            Offset = offset,
            Length = length,
        };

        return CfNative.CfExecute(&opInfo, &opParams);
    }

    public static int RetrieveData(
        long connectionKey,
        long transferKey,
        long requestKey,
        long offset,
        Span<byte> destination,
        out long returnedLength)
    {
        fixed (byte* bufPtr = destination)
        {
            var opInfo = new CF_OPERATION_INFO
            {
                StructSize = (uint)sizeof(CF_OPERATION_INFO),
                Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_RETRIEVE_DATA,
                ConnectionKey = connectionKey,
                TransferKey = transferKey,
                CorrelationVector = null,
                SyncStatus = null,
                RequestKey = requestKey,
            };

            var opParams = default(CF_OPERATION_PARAMETERS);
            opParams.ParamSize = CfAbi.RetrieveDataParamSize;
            opParams.RetrieveData = new CF_OPERATION_RETRIEVE_DATA
            {
                Flags = CF_OPERATION_RETRIEVE_DATA_FLAGS.CF_OPERATION_RETRIEVE_DATA_FLAG_NONE,
                Buffer = bufPtr,
                Offset = offset,
                Length = destination.Length,
                ReturnedLength = 0,
            };

            int hr = CfNative.CfExecute(&opInfo, &opParams);
            returnedLength = opParams.RetrieveData.ReturnedLength;
            return hr;
        }
    }

    public static int AckData(
        long connectionKey,
        long transferKey,
        long requestKey,
        long offset,
        long length,
        int status = CloudStatus.STATUS_SUCCESS)
    {
        var opInfo = new CF_OPERATION_INFO
        {
            StructSize = (uint)sizeof(CF_OPERATION_INFO),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_DATA,
            ConnectionKey = connectionKey,
            TransferKey = transferKey,
            CorrelationVector = null,
            SyncStatus = null,
            RequestKey = requestKey,
        };

        var opParams = default(CF_OPERATION_PARAMETERS);
        opParams.ParamSize = CfAbi.AckDataParamSize;
        opParams.AckData = new CF_OPERATION_ACK_DATA
        {
            Flags = CF_OPERATION_ACK_DATA_FLAGS.CF_OPERATION_ACK_DATA_FLAG_NONE,
            CompletionStatus = status,
            Offset = offset,
            Length = length,
        };

        return CfNative.CfExecute(&opInfo, &opParams);
    }

    public static int AckDehydrate(in CF_CALLBACK_INFO info, int status = CloudStatus.STATUS_SUCCESS)
    {
        var opInfo = new CF_OPERATION_INFO
        {
            StructSize = (uint)sizeof(CF_OPERATION_INFO),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_DEHYDRATE,
            ConnectionKey = info.ConnectionKey,
            TransferKey = info.TransferKey,
            CorrelationVector = info.CorrelationVector,
            SyncStatus = null,
            RequestKey = info.RequestKey,
        };

        var opParams = default(CF_OPERATION_PARAMETERS);
        opParams.ParamSize = CfAbi.AckDehydrateParamSize;
        opParams.AckDehydrate = new CF_OPERATION_ACK_DEHYDRATE
        {
            Flags = CF_OPERATION_ACK_DEHYDRATE_FLAGS.CF_OPERATION_ACK_DEHYDRATE_FLAG_NONE,
            CompletionStatus = status,
            FileIdentity = null,
            FileIdentityLength = 0,
        };

        return CfNative.CfExecute(&opInfo, &opParams);
    }

    public static int TransferPlaceholders(
        in CF_CALLBACK_INFO info,
        CF_PLACEHOLDER_CREATE_INFO* placeholders,
        uint count,
        long totalCount,
        CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS flags,
        int status,
        out uint entriesProcessed)
    {
        var opInfo = new CF_OPERATION_INFO
        {
            StructSize = (uint)sizeof(CF_OPERATION_INFO),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS,
            ConnectionKey = info.ConnectionKey,
            TransferKey = info.TransferKey,
            CorrelationVector = info.CorrelationVector,
            SyncStatus = null,
            RequestKey = info.RequestKey,
        };

        var opParams = default(CF_OPERATION_PARAMETERS);
        opParams.ParamSize = CfAbi.TransferPlaceholdersParamSize;
        opParams.TransferPlaceholders = new CF_OPERATION_TRANSFER_PLACEHOLDERS
        {
            Flags = flags,
            CompletionStatus = status,
            PlaceholderTotalCount = totalCount,
            PlaceholderArray = placeholders,
            PlaceholderCount = count,
            EntriesProcessed = 0,
        };

        int hr = CfNative.CfExecute(&opInfo, &opParams);
        entriesProcessed = opParams.TransferPlaceholders.EntriesProcessed;
        return hr;
    }
}
