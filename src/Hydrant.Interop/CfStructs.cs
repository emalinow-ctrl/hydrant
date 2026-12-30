using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Hydrant.Interop;

[StructLayout(LayoutKind.Sequential)]
public struct CF_HYDRATION_POLICY
{
    public CF_HYDRATION_POLICY_PRIMARY Primary;
    public CF_HYDRATION_POLICY_MODIFIER Modifier;
}

[StructLayout(LayoutKind.Sequential)]
public struct CF_POPULATION_POLICY
{
    public CF_POPULATION_POLICY_PRIMARY Primary;
    public CF_POPULATION_POLICY_MODIFIER Modifier;
}

[StructLayout(LayoutKind.Sequential)]
public struct CF_SYNC_POLICIES
{
    public uint StructSize;
    public CF_HYDRATION_POLICY Hydration;
    public CF_POPULATION_POLICY Population;
    public CF_INSYNC_POLICY InSync;
    public CF_HARDLINK_POLICY HardLink;
    public CF_PLACEHOLDER_MANAGEMENT_POLICY PlaceholderManagement;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CF_SYNC_REGISTRATION
{
    public uint StructSize;
    public char* ProviderName;
    public char* ProviderVersion;
    public void* SyncRootIdentity;
    public uint SyncRootIdentityLength;
    public void* FileIdentity;
    public uint FileIdentityLength;
    public Guid ProviderId;
}

[StructLayout(LayoutKind.Sequential)]
public struct FILE_BASIC_INFO
{
    public long CreationTime;
    public long LastAccessTime;
    public long LastWriteTime;
    public long ChangeTime;
    public uint FileAttributes;
}

[StructLayout(LayoutKind.Sequential)]
public struct CF_FS_METADATA
{
    public FILE_BASIC_INFO BasicInfo;
    public long FileSize;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CF_PLACEHOLDER_CREATE_INFO
{
    public char* RelativeFileName;
    public CF_FS_METADATA FsMetadata;
    public void* FileIdentity;
    public uint FileIdentityLength;
    public CF_PLACEHOLDER_CREATE_FLAGS Flags;
    public int Result;
    public long CreateUsn;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CF_CALLBACK_REGISTRATION
{
    public CF_CALLBACK_TYPE Type;
    public delegate* unmanaged[Stdcall]<CF_CALLBACK_INFO*, CF_CALLBACK_PARAMETERS*, void> Callback;

    public static CF_CALLBACK_REGISTRATION End => new()
    {
        Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE,
        Callback = null,
    };
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CF_PROCESS_INFO
{
    public uint StructSize;
    public uint ProcessId;
    public char* ImagePath;
    public char* PackageName;
    public char* ApplicationId;
    public char* CommandLine;
    public uint SessionId;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CF_CALLBACK_INFO
{
    public uint StructSize;
    public long ConnectionKey;
    public void* CallbackContext;
    public char* VolumeGuidName;
    public char* VolumeDosName;
    public uint VolumeSerialNumber;
    public long SyncRootFileId;
    public void* SyncRootIdentity;
    public uint SyncRootIdentityLength;
    public long FileId;
    public long FileSize;
    public void* FileIdentity;
    public uint FileIdentityLength;
    public char* NormalizedPath;
    public long TransferKey;
    public byte PriorityHint;
    public void* CorrelationVector;
    public CF_PROCESS_INFO* ProcessInfo;
    public long RequestKey;
}

[StructLayout(LayoutKind.Sequential)]
public struct CF_CALLBACK_CANCEL_FETCH_DATA
{
    public long FileOffset;
    public long Length;
}

[StructLayout(LayoutKind.Sequential)]
public struct CF_CALLBACK_CANCEL
{
    public CF_CALLBACK_CANCEL_FLAGS Flags;
    public CF_CALLBACK_CANCEL_FETCH_DATA FetchData;
}

[StructLayout(LayoutKind.Sequential)]
public struct CF_CALLBACK_FETCH_DATA
{
    public CF_CALLBACK_FETCH_DATA_FLAGS Flags;
    public long RequiredFileOffset;
    public long RequiredLength;
    public long OptionalFileOffset;
    public long OptionalLength;
    public long LastDehydrationTime;
    public CF_CALLBACK_DEHYDRATION_REASON LastDehydrationReason;
}

[StructLayout(LayoutKind.Sequential)]
public struct CF_CALLBACK_DEHYDRATE
{
    public CF_CALLBACK_DEHYDRATE_FLAGS Flags;
    public CF_CALLBACK_DEHYDRATION_REASON Reason;
}

[StructLayout(LayoutKind.Sequential)]
public struct CF_CALLBACK_VALIDATE_DATA
{
    public CF_CALLBACK_VALIDATE_DATA_FLAGS Flags;
    public long RequiredFileOffset;
    public long RequiredLength;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CF_CALLBACK_FETCH_PLACEHOLDERS
{
    public CF_CALLBACK_FETCH_PLACEHOLDERS_FLAGS Flags;
    public char* Pattern;
}

[StructLayout(LayoutKind.Sequential)]
public struct CF_CALLBACK_CLOSE_COMPLETION
{
    public CF_CALLBACK_CLOSE_COMPLETION_FLAGS Flags;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CF_CALLBACK_RENAME_COMPLETION
{
    public CF_CALLBACK_RENAME_COMPLETION_FLAGS Flags;

    /// <summary>The file's path before the rename, relative to its volume like <c>CF_CALLBACK_INFO.NormalizedPath</c>.</summary>
    public char* SourcePath;
}

[StructLayout(LayoutKind.Explicit)]
public struct CF_CALLBACK_PARAMETERS
{
    [FieldOffset(0)]
    public uint ParamSize;

    [FieldOffset(8)]
    public CF_CALLBACK_CANCEL Cancel;

    [FieldOffset(8)]
    public CF_CALLBACK_FETCH_DATA FetchData;

    [FieldOffset(8)]
    public CF_CALLBACK_VALIDATE_DATA ValidateData;

    [FieldOffset(8)]
    public CF_CALLBACK_FETCH_PLACEHOLDERS FetchPlaceholders;

    [FieldOffset(8)]
    public CF_CALLBACK_CLOSE_COMPLETION CloseCompletion;

    [FieldOffset(8)]
    public CF_CALLBACK_RENAME_COMPLETION RenameCompletion;

    [FieldOffset(8)]
    public CF_CALLBACK_DEHYDRATE Dehydrate;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CF_OPERATION_INFO
{
    public uint StructSize;
    public CF_OPERATION_TYPE Type;
    public long ConnectionKey;
    public long TransferKey;
    public void* CorrelationVector;
    public void* SyncStatus;
    public long RequestKey;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CF_OPERATION_TRANSFER_DATA
{
    public CF_OPERATION_TRANSFER_DATA_FLAGS Flags;
    public int CompletionStatus;
    public void* Buffer;
    public long Offset;
    public long Length;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CF_OPERATION_RETRIEVE_DATA
{
    public CF_OPERATION_RETRIEVE_DATA_FLAGS Flags;
    public void* Buffer;
    public long Offset;
    public long Length;
    public long ReturnedLength;
}

[StructLayout(LayoutKind.Sequential)]
public struct CF_OPERATION_ACK_DATA
{
    public CF_OPERATION_ACK_DATA_FLAGS Flags;
    public int CompletionStatus;
    public long Offset;
    public long Length;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CF_OPERATION_TRANSFER_PLACEHOLDERS
{
    public CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS Flags;
    public int CompletionStatus;
    public long PlaceholderTotalCount;
    public CF_PLACEHOLDER_CREATE_INFO* PlaceholderArray;
    public uint PlaceholderCount;
    public uint EntriesProcessed;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CF_OPERATION_ACK_DEHYDRATE
{
    public CF_OPERATION_ACK_DEHYDRATE_FLAGS Flags;
    public int CompletionStatus;
    public void* FileIdentity;
    public uint FileIdentityLength;
}

[StructLayout(LayoutKind.Explicit)]
public struct CF_OPERATION_PARAMETERS
{
    [FieldOffset(0)]
    public uint ParamSize;

    [FieldOffset(8)]
    public CF_OPERATION_TRANSFER_DATA TransferData;

    [FieldOffset(8)]
    public CF_OPERATION_RETRIEVE_DATA RetrieveData;

    [FieldOffset(8)]
    public CF_OPERATION_ACK_DATA AckData;

    [FieldOffset(8)]
    public CF_OPERATION_TRANSFER_PLACEHOLDERS TransferPlaceholders;

    [FieldOffset(8)]
    public CF_OPERATION_ACK_DEHYDRATE AckDehydrate;
}

[StructLayout(LayoutKind.Sequential)]
public struct CF_FILE_RANGE
{
    public long StartingOffset;
    public long Length;
}

[StructLayout(LayoutKind.Sequential)]
public struct CF_PLACEHOLDER_STANDARD_INFO
{
    public long OnDiskDataSize;
    public long ValidatedDataSize;
    public long ModifiedDataSize;
    public long PropertiesSize;
    public CF_PIN_STATE PinState;
    public CF_IN_SYNC_STATE InSyncState;
    public long FileId;
    public long SyncRootFileId;
    public uint FileIdentityLength;
    public byte FileIdentityFirstByte;
}

public static unsafe class CfAbi
{
    public const long CfEof = -1;
    public const uint MaxFileIdentityLength = 4096;

    // Matches Windows SDK macro: CF_SIZE_OF_OP_PARAM(field) = offsetof(CF_OPERATION_PARAMETERS, field) + sizeof(field)
    public static uint TransferDataParamSize
    {
        get
        {
            CF_OPERATION_PARAMETERS p = default;
            return (uint)(Off(&p, &p.TransferData) + sizeof(CF_OPERATION_TRANSFER_DATA));
        }
    }

    public static uint RetrieveDataParamSize
    {
        get
        {
            CF_OPERATION_PARAMETERS p = default;
            return (uint)(Off(&p, &p.RetrieveData) + sizeof(CF_OPERATION_RETRIEVE_DATA));
        }
    }

    public static uint AckDataParamSize
    {
        get
        {
            CF_OPERATION_PARAMETERS p = default;
            return (uint)(Off(&p, &p.AckData) + sizeof(CF_OPERATION_ACK_DATA));
        }
    }

    public static uint TransferPlaceholdersParamSize
    {
        get
        {
            CF_OPERATION_PARAMETERS p = default;
            return (uint)(Off(&p, &p.TransferPlaceholders) + sizeof(CF_OPERATION_TRANSFER_PLACEHOLDERS));
        }
    }

    public static uint AckDehydrateParamSize
    {
        get
        {
            CF_OPERATION_PARAMETERS p = default;
            return (uint)(Off(&p, &p.AckDehydrate) + sizeof(CF_OPERATION_ACK_DEHYDRATE));
        }
    }

    // Matches Windows SDK offset calculations for CF_CALLBACK_PARAMETERS
    public static uint FetchDataCallbackParamSize
    {
        get
        {
            CF_CALLBACK_PARAMETERS p = default;
            return (uint)(Off(&p, &p.FetchData) + sizeof(CF_CALLBACK_FETCH_DATA));
        }
    }

    public static uint CancelFetchDataCallbackParamSize
    {
        get
        {
            CF_CALLBACK_PARAMETERS p = default;
            return (uint)(Off(&p, &p.Cancel) + sizeof(CF_CALLBACK_CANCEL));
        }
    }

    public static int Off(void* basePtr, void* fieldPtr) => (int)((byte*)fieldPtr - (byte*)basePtr);

    public static IReadOnlyList<string> DumpAbiLayout()
    {
        var lines = new List<string>(64);

        CF_SYNC_POLICIES sp = default;
        CF_SYNC_REGISTRATION sr = default;
        CF_FS_METADATA fm = default;
        CF_PLACEHOLDER_CREATE_INFO pci = default;
        CF_CALLBACK_REGISTRATION cbr = default;
        CF_PROCESS_INFO pi = default;
        CF_CALLBACK_INFO cbi = default;
        CF_CALLBACK_PARAMETERS cbp = default;
        CF_OPERATION_INFO coi = default;
        CF_OPERATION_PARAMETERS cop = default;
        CF_PLACEHOLDER_STANDARD_INFO psi = default;

        lines.Add($"sizeof.CF_HYDRATION_POLICY={sizeof(CF_HYDRATION_POLICY)}");
        lines.Add($"sizeof.CF_POPULATION_POLICY={sizeof(CF_POPULATION_POLICY)}");
        lines.Add($"sizeof.CF_SYNC_POLICIES={sizeof(CF_SYNC_POLICIES)}");
        lines.Add($"offsetof.CF_SYNC_POLICIES.PlaceholderManagement={Off(&sp, &sp.PlaceholderManagement)}");

        lines.Add($"sizeof.CF_SYNC_REGISTRATION={sizeof(CF_SYNC_REGISTRATION)}");
        lines.Add($"offsetof.CF_SYNC_REGISTRATION.ProviderName={Off(&sr, &sr.ProviderName)}");
        lines.Add($"offsetof.CF_SYNC_REGISTRATION.SyncRootIdentityLength={Off(&sr, &sr.SyncRootIdentityLength)}");
        lines.Add($"offsetof.CF_SYNC_REGISTRATION.FileIdentity={Off(&sr, &sr.FileIdentity)}");
        lines.Add($"offsetof.CF_SYNC_REGISTRATION.ProviderId={Off(&sr, &sr.ProviderId)}");

        lines.Add($"sizeof.FILE_BASIC_INFO={sizeof(FILE_BASIC_INFO)}");
        lines.Add($"sizeof.CF_FS_METADATA={sizeof(CF_FS_METADATA)}");
        lines.Add($"offsetof.CF_FS_METADATA.FileSize={Off(&fm, &fm.FileSize)}");

        lines.Add($"sizeof.CF_PLACEHOLDER_CREATE_INFO={sizeof(CF_PLACEHOLDER_CREATE_INFO)}");
        lines.Add($"offsetof.CF_PLACEHOLDER_CREATE_INFO.FsMetadata={Off(&pci, &pci.FsMetadata)}");
        lines.Add($"offsetof.CF_PLACEHOLDER_CREATE_INFO.FileIdentity={Off(&pci, &pci.FileIdentity)}");
        lines.Add($"offsetof.CF_PLACEHOLDER_CREATE_INFO.Flags={Off(&pci, &pci.Flags)}");
        lines.Add($"offsetof.CF_PLACEHOLDER_CREATE_INFO.Result={Off(&pci, &pci.Result)}");
        lines.Add($"offsetof.CF_PLACEHOLDER_CREATE_INFO.CreateUsn={Off(&pci, &pci.CreateUsn)}");

        lines.Add($"sizeof.CF_CALLBACK_REGISTRATION={sizeof(CF_CALLBACK_REGISTRATION)}");
        lines.Add($"offsetof.CF_CALLBACK_REGISTRATION.Callback={Off(&cbr, &cbr.Callback)}");

        lines.Add($"sizeof.CF_PROCESS_INFO={sizeof(CF_PROCESS_INFO)}");
        lines.Add($"offsetof.CF_PROCESS_INFO.ImagePath={Off(&pi, &pi.ImagePath)}");
        lines.Add($"offsetof.CF_PROCESS_INFO.SessionId={Off(&pi, &pi.SessionId)}");

        lines.Add($"sizeof.CF_CALLBACK_INFO={sizeof(CF_CALLBACK_INFO)}");
        lines.Add($"offsetof.CF_CALLBACK_INFO.ConnectionKey={Off(&cbi, &cbi.ConnectionKey)}");
        lines.Add($"offsetof.CF_CALLBACK_INFO.VolumeSerialNumber={Off(&cbi, &cbi.VolumeSerialNumber)}");
        lines.Add($"offsetof.CF_CALLBACK_INFO.FileSize={Off(&cbi, &cbi.FileSize)}");
        lines.Add($"offsetof.CF_CALLBACK_INFO.NormalizedPath={Off(&cbi, &cbi.NormalizedPath)}");
        lines.Add($"offsetof.CF_CALLBACK_INFO.TransferKey={Off(&cbi, &cbi.TransferKey)}");
        lines.Add($"offsetof.CF_CALLBACK_INFO.PriorityHint={Off(&cbi, &cbi.PriorityHint)}");
        lines.Add($"offsetof.CF_CALLBACK_INFO.CorrelationVector={Off(&cbi, &cbi.CorrelationVector)}");
        lines.Add($"offsetof.CF_CALLBACK_INFO.ProcessInfo={Off(&cbi, &cbi.ProcessInfo)}");
        lines.Add($"offsetof.CF_CALLBACK_INFO.RequestKey={Off(&cbi, &cbi.RequestKey)}");

        lines.Add($"sizeof.CF_CALLBACK_PARAMETERS={sizeof(CF_CALLBACK_PARAMETERS)}");
        lines.Add($"offsetof.CF_CALLBACK_PARAMETERS.Cancel={Off(&cbp, &cbp.Cancel)}");
        lines.Add($"offsetof.CF_CALLBACK_PARAMETERS.Cancel.FetchData.FileOffset={Off(&cbp, &cbp.Cancel.FetchData.FileOffset)}");
        lines.Add($"offsetof.CF_CALLBACK_PARAMETERS.Cancel.FetchData.Length={Off(&cbp, &cbp.Cancel.FetchData.Length)}");
        lines.Add($"offsetof.CF_CALLBACK_PARAMETERS.FetchData={Off(&cbp, &cbp.FetchData)}");
        lines.Add($"offsetof.CF_CALLBACK_PARAMETERS.FetchData.RequiredFileOffset={Off(&cbp, &cbp.FetchData.RequiredFileOffset)}");
        lines.Add($"offsetof.CF_CALLBACK_PARAMETERS.FetchData.LastDehydrationReason={Off(&cbp, &cbp.FetchData.LastDehydrationReason)}");

        lines.Add($"sizeof.CF_OPERATION_INFO={sizeof(CF_OPERATION_INFO)}");
        lines.Add($"offsetof.CF_OPERATION_INFO.ConnectionKey={Off(&coi, &coi.ConnectionKey)}");
        lines.Add($"offsetof.CF_OPERATION_INFO.TransferKey={Off(&coi, &coi.TransferKey)}");
        lines.Add($"offsetof.CF_OPERATION_INFO.RequestKey={Off(&coi, &coi.RequestKey)}");

        lines.Add($"sizeof.CF_OPERATION_PARAMETERS={sizeof(CF_OPERATION_PARAMETERS)}");
        lines.Add($"offsetof.CF_OPERATION_PARAMETERS.TransferData={Off(&cop, &cop.TransferData)}");
        lines.Add($"offsetof.CF_OPERATION_PARAMETERS.TransferData.CompletionStatus={Off(&cop, &cop.TransferData.CompletionStatus)}");
        lines.Add($"offsetof.CF_OPERATION_PARAMETERS.TransferData.Buffer={Off(&cop, &cop.TransferData.Buffer)}");
        lines.Add($"offsetof.CF_OPERATION_PARAMETERS.TransferData.Offset={Off(&cop, &cop.TransferData.Offset)}");
        lines.Add($"offsetof.CF_OPERATION_PARAMETERS.TransferData.Length={Off(&cop, &cop.TransferData.Length)}");
        lines.Add($"paramsize.TransferData={TransferDataParamSize}");
        lines.Add($"paramsize.RetrieveData={RetrieveDataParamSize}");
        lines.Add($"paramsize.AckData={AckDataParamSize}");
        lines.Add($"paramsize.TransferPlaceholders={TransferPlaceholdersParamSize}");
        lines.Add($"paramsize.AckDehydrate={AckDehydrateParamSize}");
        lines.Add($"offsetof.CF_CALLBACK_PARAMETERS.ValidateData={Off(&cbp, &cbp.ValidateData)}");
        lines.Add($"offsetof.CF_CALLBACK_PARAMETERS.FetchPlaceholders={Off(&cbp, &cbp.FetchPlaceholders)}");
        lines.Add($"offsetof.CF_CALLBACK_PARAMETERS.CloseCompletion={Off(&cbp, &cbp.CloseCompletion)}");
        lines.Add($"offsetof.CF_CALLBACK_PARAMETERS.RenameCompletion={Off(&cbp, &cbp.RenameCompletion)}");
        lines.Add($"offsetof.CF_CALLBACK_PARAMETERS.RenameCompletion.SourcePath={Off(&cbp, &cbp.RenameCompletion.SourcePath)}");
        lines.Add($"offsetof.CF_OPERATION_PARAMETERS.TransferPlaceholders={Off(&cop, &cop.TransferPlaceholders)}");

        lines.Add($"sizeof.CF_FILE_RANGE={sizeof(CF_FILE_RANGE)}");
        lines.Add($"sizeof.CF_PLACEHOLDER_STANDARD_INFO={sizeof(CF_PLACEHOLDER_STANDARD_INFO)}");
        lines.Add($"offsetof.CF_PLACEHOLDER_STANDARD_INFO.PinState={Off(&psi, &psi.PinState)}");
        lines.Add($"offsetof.CF_PLACEHOLDER_STANDARD_INFO.InSyncState={Off(&psi, &psi.InSyncState)}");
        lines.Add($"offsetof.CF_PLACEHOLDER_STANDARD_INFO.FileId={Off(&psi, &psi.FileId)}");
        lines.Add($"offsetof.CF_PLACEHOLDER_STANDARD_INFO.FileIdentityLength={Off(&psi, &psi.FileIdentityLength)}");
        lines.Add($"offsetof.CF_PLACEHOLDER_STANDARD_INFO.FileIdentity={Off(&psi, &psi.FileIdentityFirstByte)}");

        lines.Add($"enum.CF_HYDRATION_POLICY_PARTIAL={(uint)CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_PARTIAL}");
        lines.Add($"enum.CF_HYDRATION_POLICY_MODIFIER_AUTO_DEHYDRATION_ALLOWED={(uint)CF_HYDRATION_POLICY_MODIFIER.CF_HYDRATION_POLICY_MODIFIER_AUTO_DEHYDRATION_ALLOWED}");
        lines.Add($"enum.CF_CONNECT_FLAG_BLOCK_SELF_IMPLICIT_HYDRATION={(uint)CF_CONNECT_FLAGS.CF_CONNECT_FLAG_BLOCK_SELF_IMPLICIT_HYDRATION}");
        lines.Add($"enum.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA={(uint)CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA}");
        lines.Add($"enum.CF_CALLBACK_TYPE_NOTIFY_DEHYDRATE={(uint)CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DEHYDRATE}");
        lines.Add($"enum.CF_CALLBACK_DEHYDRATION_REASON_USER_MANUAL={(uint)CF_CALLBACK_DEHYDRATION_REASON.CF_CALLBACK_DEHYDRATION_REASON_USER_MANUAL}");
        lines.Add($"enum.CF_CALLBACK_DEHYDRATION_REASON_SYSTEM_LOW_SPACE={(uint)CF_CALLBACK_DEHYDRATION_REASON.CF_CALLBACK_DEHYDRATION_REASON_SYSTEM_LOW_SPACE}");
        lines.Add($"enum.CF_CALLBACK_DEHYDRATION_REASON_SYSTEM_INACTIVITY={(uint)CF_CALLBACK_DEHYDRATION_REASON.CF_CALLBACK_DEHYDRATION_REASON_SYSTEM_INACTIVITY}");
        lines.Add($"enum.CF_CALLBACK_DEHYDRATION_REASON_SYSTEM_OS_UPGRADE={(uint)CF_CALLBACK_DEHYDRATION_REASON.CF_CALLBACK_DEHYDRATION_REASON_SYSTEM_OS_UPGRADE}");
        lines.Add($"enum.CF_OPERATION_TYPE_TRANSFER_DATA={(uint)CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA}");
        lines.Add($"enum.CF_OPERATION_TYPE_ACK_DEHYDRATE={(uint)CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_DEHYDRATE}");
        lines.Add($"enum.CF_PLACEHOLDER_STATE_PARTIALLY_ON_DISK={(uint)CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIALLY_ON_DISK}");

        return lines;
    }
}
