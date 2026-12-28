using System.Runtime.Versioning;
using Hydrant.Core;
using Hydrant.Interop;

namespace Hydrant.Cli;

[SupportedOSPlatform("windows10.0.16299")]
internal sealed unsafe class Win32CfExecutor : ICfExecutor
{
    public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data)
    {
        RangeMath.ValidateTransferRange(offset, data.Length, context.FileSize);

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

            return CfNative.CfExecute(&opInfo, &opParams);
        }
    }

    public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus)
    {
        RangeMath.ValidateTransferRange(offset, length, context.FileSize);
        int normalized = CloudStatus.NormalizeFailureStatus(cloudStatus);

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
}
