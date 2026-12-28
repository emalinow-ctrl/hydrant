/*
 * hydrantflt.c
 *
 * Experimental Windows File System Minifilter layered above cldflt.sys
 * (Altitude 370050 > cldflt.sys 180451).
 *
 * Purpose:
 *   Work around Microsoft cldflt.sys Win32 Error 327 (STATUS_INVALID_OFFSET_ALIGNMENT)
 *   and Win32 Error 379 (ERROR_CLOUD_FILE_NOT_SUPPORTED) on persistent
 *   CF_HYDRATION_POLICY_PARTIAL / PROGRESSIVE cloud placeholders when callers issue
 *   unaligned cached reads crossing hydrated/unhydrated boundaries.
 *
 * Strategy:
 *   1. Zero PostCreate overhead: we only inspect a stream lazily on the first
 *      unaligned cached read (PASSIVE_LEVEL, non-paging, non-nocache), querying
 *      FileBasicInformation (universally supported on NTFS + cldflt.sys) and caching
 *      IsCloudPlaceholder (TRUE or FALSE) in FLT_STREAM_CONTEXT.
 *   2. For unaligned cached reads on Cloud Files placeholders:
 *        - Fast I/O is converted to IRP_MJ_READ via FLT_PREOP_DISALLOW_FASTIO.
 *        - IRP_MJ_READ is rounded outward to 4 KB boundaries and re-issued strictly
 *          below our instance via FltReadFile (hitting cldflt.sys with a 4 KB-aligned
 *          request that never triggers Error 327 / 379).
 *        - The exact requested sub-range is copied into the caller's locked buffer
 *          and the original IRP is completed with FLT_PREOP_COMPLETE.
 */

#include <fltKernel.h>
#include <dontuse.h>
#include <suppress.h>

#pragma prefast(disable:__WARNING_ENCODE_MEMBER_FUNCTION_POINTER, "Not valid for kernel mode drivers")

#define HYDRANT_POOL_TAG            'rdyH'
#define HYDRANT_PAGE_SIZE           4096ULL
#define HYDRANT_PAGE_MASK           (HYDRANT_PAGE_SIZE - 1ULL)
#define HYDRANT_MAX_BOUNCE_BYTES    (4U * 1024U * 1024U) /* 4 MiB bounce cap */

#ifndef FILE_ATTRIBUTE_RECALL_ON_OPEN
#define FILE_ATTRIBUTE_RECALL_ON_OPEN        0x00040000UL
#endif
#ifndef FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
#define FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS 0x00400000UL
#endif
#ifndef FILE_ATTRIBUTE_OFFLINE
#define FILE_ATTRIBUTE_OFFLINE               0x00001000UL
#endif

#define HYDRANT_CLOUD_ATTR_MASK \
    (FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS | FILE_ATTRIBUTE_RECALL_ON_OPEN | FILE_ATTRIBUTE_OFFLINE)

#ifndef STATUS_CLOUD_FILE_NOT_SUPPORTED
#define STATUS_CLOUD_FILE_NOT_SUPPORTED      ((NTSTATUS)0xC000CF0BL)
#endif

typedef struct _HYDRANT_STREAM_CONTEXT {
    BOOLEAN IsCloudPlaceholder;
} HYDRANT_STREAM_CONTEXT, *PHYDRANT_STREAM_CONTEXT;

static PFLT_FILTER gFilterHandle = NULL;
static LONG64 gAlignedBounceCount = 0;

DRIVER_INITIALIZE DriverEntry;
NTSTATUS DriverEntry(_In_ PDRIVER_OBJECT DriverObject, _In_ PUNICODE_STRING RegistryPath);

static NTSTATUS HydrantUnload(_In_ FLT_FILTER_UNLOAD_FLAGS Flags);
static NTSTATUS HydrantInstanceSetup(
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _In_ FLT_INSTANCE_SETUP_FLAGS Flags,
    _In_ DEVICE_TYPE VolumeDeviceType,
    _In_ FLT_FILESYSTEM_TYPE VolumeFilesystemType);
static NTSTATUS HydrantInstanceQueryTeardown(
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _In_ FLT_INSTANCE_QUERY_TEARDOWN_FLAGS Flags);

static FLT_PREOP_CALLBACK_STATUS HydrantPreRead(
    _Inout_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _Flt_CompletionContext_Outptr_ PVOID *CompletionContext);

static CONST FLT_CONTEXT_REGISTRATION gContextRegistrations[] = {
    {
        FLT_STREAM_CONTEXT,
        0,
        NULL,
        sizeof(HYDRANT_STREAM_CONTEXT),
        HYDRANT_POOL_TAG,
        NULL,
        NULL,
        NULL
    },
    { FLT_CONTEXT_END }
};

static CONST FLT_OPERATION_REGISTRATION gCallbacks[] = {
    {
        IRP_MJ_READ,
        0,
        HydrantPreRead,
        NULL
    },
    { IRP_MJ_OPERATION_END }
};

static CONST FLT_REGISTRATION gFilterRegistration = {
    sizeof(FLT_REGISTRATION),
    FLT_REGISTRATION_VERSION,
    0,
    gContextRegistrations,
    gCallbacks,
    HydrantUnload,
    HydrantInstanceSetup,
    HydrantInstanceQueryTeardown,
    NULL,
    NULL,
    NULL,
    NULL,
    NULL,
    NULL
};

NTSTATUS DriverEntry(
    _In_ PDRIVER_OBJECT DriverObject,
    _In_ PUNICODE_STRING RegistryPath)
{
    NTSTATUS status;
    UNREFERENCED_PARAMETER(RegistryPath);

    ExInitializeDriverRuntime(DrvRtPoolNxOptIn);

    status = FltRegisterFilter(DriverObject, &gFilterRegistration, &gFilterHandle);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    status = FltStartFiltering(gFilterHandle);
    if (!NT_SUCCESS(status)) {
        FltUnregisterFilter(gFilterHandle);
        gFilterHandle = NULL;
        return status;
    }

    DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_INFO_LEVEL,
        "[hydrantflt] Loaded and filtering NTFS volumes.\n");
    return STATUS_SUCCESS;
}

static NTSTATUS HydrantUnload(_In_ FLT_FILTER_UNLOAD_FLAGS Flags)
{
    UNREFERENCED_PARAMETER(Flags);

    if (gFilterHandle != NULL) {
        FltUnregisterFilter(gFilterHandle);
        gFilterHandle = NULL;
    }

    DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_INFO_LEVEL,
        "[hydrantflt] Unloaded (aligned bounce reads served: %lld).\n",
        (long long)InterlockedCompareExchange64(&gAlignedBounceCount, 0, 0));
    return STATUS_SUCCESS;
}

static NTSTATUS HydrantInstanceSetup(
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _In_ FLT_INSTANCE_SETUP_FLAGS Flags,
    _In_ DEVICE_TYPE VolumeDeviceType,
    _In_ FLT_FILESYSTEM_TYPE VolumeFilesystemType)
{
    UNREFERENCED_PARAMETER(FltObjects);
    UNREFERENCED_PARAMETER(Flags);
    UNREFERENCED_PARAMETER(VolumeDeviceType);

    /* Cloud Files (cldflt.sys) only operates on NTFS volumes. */
    if (VolumeFilesystemType != FLT_FSTYPE_NTFS) {
        return STATUS_FLT_DO_NOT_ATTACH;
    }

    return STATUS_SUCCESS;
}

static NTSTATUS HydrantInstanceQueryTeardown(
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _In_ FLT_INSTANCE_QUERY_TEARDOWN_FLAGS Flags)
{
    UNREFERENCED_PARAMETER(FltObjects);
    UNREFERENCED_PARAMETER(Flags);
    return STATUS_SUCCESS;
}

static BOOLEAN HydrantIsCloudStream(_In_ PCFLT_RELATED_OBJECTS FltObjects)
{
    NTSTATUS status;
    PHYDRANT_STREAM_CONTEXT ctx = NULL;
    FILE_BASIC_INFORMATION basicInfo;
    BOOLEAN isCloud = FALSE;

    status = FltGetStreamContext(FltObjects->Instance, FltObjects->FileObject, (PFLT_CONTEXT *)&ctx);
    if (NT_SUCCESS(status)) {
        isCloud = ctx->IsCloudPlaceholder;
        FltReleaseContext(ctx);
        return isCloud;
    }

    RtlZeroMemory(&basicInfo, sizeof(basicInfo));
    status = FltQueryInformationFile(
        FltObjects->Instance,
        FltObjects->FileObject,
        &basicInfo,
        sizeof(basicInfo),
        FileBasicInformation,
        NULL);
    if (!NT_SUCCESS(status)) {
        return FALSE;
    }

    isCloud = FlagOn(basicInfo.FileAttributes, HYDRANT_CLOUD_ATTR_MASK) ? TRUE : FALSE;

    /* Cache result (both TRUE and FALSE) on the stream so subsequent reads cost 0 syscalls. */
    if (NT_SUCCESS(FltAllocateContext(
            gFilterHandle,
            FLT_STREAM_CONTEXT,
            sizeof(HYDRANT_STREAM_CONTEXT),
            PagedPool,
            (PFLT_CONTEXT *)&ctx))) {
        ctx->IsCloudPlaceholder = isCloud;
        (VOID)FltSetStreamContext(
            FltObjects->Instance,
            FltObjects->FileObject,
            FLT_SET_CONTEXT_KEEP_IF_EXISTS,
            ctx,
            NULL);
        FltReleaseContext(ctx);
    }

    return isCloud;
}

static NTSTATUS HydrantReadViaSyncHandle(
    _In_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _In_ PLARGE_INTEGER ReadOffset,
    _In_ ULONG AlignedLen,
    _Out_writes_bytes_(AlignedLen) PVOID BounceBuf,
    _Out_ PULONG BytesRead)
{
    NTSTATUS status;
    PFLT_FILE_NAME_INFORMATION nameInfo = NULL;
    OBJECT_ATTRIBUTES oa;
    IO_STATUS_BLOCK iosb;
    HANDLE syncHandle = NULL;
    PFILE_OBJECT syncFileObj = NULL;

    *BytesRead = 0;

    status = FltGetFileNameInformation(
        Data,
        FLT_FILE_NAME_OPENED | FLT_FILE_NAME_QUERY_DEFAULT,
        &nameInfo);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    InitializeObjectAttributes(
        &oa,
        &nameInfo->Name,
        OBJ_KERNEL_HANDLE | OBJ_CASE_INSENSITIVE,
        NULL,
        NULL);

    RtlZeroMemory(&iosb, sizeof(iosb));
    status = FltCreateFileEx(
        gFilterHandle,
        FltObjects->Instance,
        &syncHandle,
        &syncFileObj,
        FILE_READ_DATA | SYNCHRONIZE,
        &oa,
        &iosb,
        NULL,
        FILE_ATTRIBUTE_NORMAL,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        FILE_OPEN,
        FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE,
        NULL,
        0,
        IO_IGNORE_SHARE_ACCESS_CHECK);

    FltReleaseFileNameInformation(nameInfo);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    /*
     * Defense against rename/symlink TOCTOU between Create and Read:
     * verify the reopened handle resolves to the exact same NTFS stream (FsContext).
     */
    if (syncFileObj->FsContext == NULL ||
        syncFileObj->FsContext != FltObjects->FileObject->FsContext) {
        ObDereferenceObject(syncFileObj);
        FltClose(syncHandle);
        return STATUS_OBJECT_NAME_COLLISION;
    }

    status = FltReadFile(
        FltObjects->Instance,
        syncFileObj,
        ReadOffset,
        AlignedLen,
        BounceBuf,
        FLTFL_IO_OPERATION_DO_NOT_UPDATE_BYTE_OFFSET,
        BytesRead,
        NULL,
        NULL);

    ObDereferenceObject(syncFileObj);
    FltClose(syncHandle);
    return status;
}

static FLT_PREOP_CALLBACK_STATUS HydrantPreRead(
    _Inout_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _Flt_CompletionContext_Outptr_ PVOID *CompletionContext)
{
    PFLT_IO_PARAMETER_BLOCK iopb = Data->Iopb;
    NTSTATUS status;
    ULONG reqLen;
    LONGLONG reqOffset;
    ULONGLONG alignedStart;
    ULONGLONG alignedEnd;
    ULONGLONG alignedSpan;
    ULONG headPad;
    ULONG alignedLen;
    PVOID bounceBuf = NULL;
    PVOID callerBuf = NULL;
    LARGE_INTEGER readOffset;
    FILE_STANDARD_INFORMATION stdInfo;
    ULONGLONG fileSize;
    ULONG bytesRead = 0;
    ULONG copyLen = 0;

    *CompletionContext = NULL;

    /* Never touch paging I/O or non-cached I/O (already aligned or under MM locks). */
    if (FlagOn(iopb->IrpFlags, IRP_PAGING_IO | IRP_SYNCHRONOUS_PAGING_IO | IRP_NOCACHE)) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    /* Require read access on the caller's FileObject. */
    if (FltObjects->FileObject == NULL || !FltObjects->FileObject->ReadAccess) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    reqLen = iopb->Parameters.Read.Length;
    if (reqLen == 0 || reqLen > HYDRANT_MAX_BOUNCE_BYTES) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    reqOffset = iopb->Parameters.Read.ByteOffset.QuadPart;
    if (iopb->Parameters.Read.ByteOffset.LowPart == FILE_USE_FILE_POINTER_POSITION &&
        iopb->Parameters.Read.ByteOffset.HighPart == -1) {
        reqOffset = FltObjects->FileObject->CurrentByteOffset.QuadPart;
    }

    /* Guard against negative offsets and 64-bit integer overflow in alignment rounding. */
    if (reqOffset < 0 ||
        (ULONGLONG)reqOffset > ((ULONGLONG)MAXLONGLONG - (ULONGLONG)HYDRANT_MAX_BOUNCE_BYTES - (2ULL * HYDRANT_PAGE_SIZE))) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    /* Already 4 KB aligned on both offset and length -> pass straight to cldflt.sys. */
    if (((ULONGLONG)reqOffset & HYDRANT_PAGE_MASK) == 0 &&
        ((ULONGLONG)reqLen & HYDRANT_PAGE_MASK) == 0) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    /* Convert Fast I/O unaligned reads into standard IRP_MJ_READ so we can inspect/bounce safely. */
    if (FLT_IS_FASTIO_OPERATION(Data)) {
        return FLT_PREOP_DISALLOW_FASTIO;
    }

    if (KeGetCurrentIrql() != PASSIVE_LEVEL) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    if (!HydrantIsCloudStream(FltObjects)) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    alignedStart = (ULONGLONG)reqOffset & ~HYDRANT_PAGE_MASK;
    headPad = (ULONG)((ULONGLONG)reqOffset - alignedStart);
    alignedEnd = ((ULONGLONG)reqOffset + (ULONGLONG)reqLen + HYDRANT_PAGE_MASK) & ~HYDRANT_PAGE_MASK;

    /* Clamp alignedEnd to EndOfFile: cldflt.sys requires exact EOF length at the tail. */
    RtlZeroMemory(&stdInfo, sizeof(stdInfo));
    status = FltQueryInformationFile(
        FltObjects->Instance,
        FltObjects->FileObject,
        &stdInfo,
        sizeof(stdInfo),
        FileStandardInformation,
        NULL);
    if (NT_SUCCESS(status) && stdInfo.EndOfFile.QuadPart >= 0) {
        fileSize = (ULONGLONG)stdInfo.EndOfFile.QuadPart;
        if ((ULONGLONG)reqOffset >= fileSize) {
            Data->IoStatus.Status = STATUS_END_OF_FILE;
            Data->IoStatus.Information = 0;
            return FLT_PREOP_COMPLETE;
        }
        if (alignedEnd > fileSize) {
            alignedEnd = fileSize;
        }
    }

    alignedSpan = alignedEnd - alignedStart;
    if (alignedSpan == 0 || alignedSpan > (HYDRANT_MAX_BOUNCE_BYTES + (2ULL * HYDRANT_PAGE_SIZE))) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }
    alignedLen = (ULONG)alignedSpan;

    /*
     * Safely resolve caller's destination buffer:
     *   - If an MDL is already present, map it with MdlMappingNoExecute.
     *   - If RequestorMode == UserMode, lock the user buffer into an MDL via
     *     FltLockUserBuffer. NEVER fall back to a raw UserMode ReadBuffer pointer
     *     (prevents kernel BSOD / arbitrary kernel write / VirtualFree TOCTOU).
     *   - If RequestorMode == KernelMode with no MDL, ReadBuffer is a kernel pointer.
     */
    if (iopb->Parameters.Read.MdlAddress != NULL) {
        callerBuf = MmGetSystemAddressForMdlSafe(
            iopb->Parameters.Read.MdlAddress,
            NormalPagePriority | MdlMappingNoExecute);
    } else if (Data->RequestorMode == KernelMode) {
        callerBuf = iopb->Parameters.Read.ReadBuffer;
    } else {
        status = FltLockUserBuffer(Data);
        if (!NT_SUCCESS(status) || iopb->Parameters.Read.MdlAddress == NULL) {
            return FLT_PREOP_SUCCESS_NO_CALLBACK;
        }
        callerBuf = MmGetSystemAddressForMdlSafe(
            iopb->Parameters.Read.MdlAddress,
            NormalPagePriority | MdlMappingNoExecute);
    }

    if (callerBuf == NULL) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    bounceBuf = FltAllocatePoolAlignedWithTag(
        FltObjects->Instance,
        NonPagedPoolNx,
        alignedLen,
        HYDRANT_POOL_TAG);
    if (bounceBuf == NULL) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    /* Zero pool memory so uninitialized kernel heap bytes can never leak to user mode. */
    RtlZeroMemory(bounceBuf, alignedLen);

    readOffset.QuadPart = (LONGLONG)alignedStart;

    /*
     * Only issue synchronous FltReadFile directly on FO_SYNCHRONOUS_IO file objects.
     * On FILE_FLAG_OVERLAPPED (!FO_SYNCHRONOUS_IO) handles, cldflt.sys can either fail
     * with STATUS_CLOUD_FILE_NOT_SUPPORTED (Win32 379) or pend the read asynchronously
     * (and NT_SUCCESS(STATUS_PENDING) is TRUE). Use an internal synchronous kernel handle
     * strictly below our instance so the bounce read is guaranteed synchronous and complete.
     */
    if (FlagOn(FltObjects->FileObject->Flags, FO_SYNCHRONOUS_IO)) {
        status = FltReadFile(
            FltObjects->Instance,
            FltObjects->FileObject,
            &readOffset,
            alignedLen,
            bounceBuf,
            FLTFL_IO_OPERATION_DO_NOT_UPDATE_BYTE_OFFSET,
            &bytesRead,
            NULL,
            NULL);
    } else {
        status = HydrantReadViaSyncHandle(
            Data,
            FltObjects,
            &readOffset,
            alignedLen,
            bounceBuf,
            &bytesRead);
    }

    if (NT_SUCCESS(status) && status != STATUS_PENDING) {
        if (bytesRead > alignedLen) {
            bytesRead = alignedLen;
        }
        if (bytesRead > headPad) {
            ULONG avail = bytesRead - headPad;
            copyLen = (avail < reqLen) ? avail : reqLen;
            RtlCopyMemory(callerBuf, (PUCHAR)bounceBuf + headPad, copyLen);
            Data->IoStatus.Status = STATUS_SUCCESS;
            Data->IoStatus.Information = copyLen;
        } else {
            Data->IoStatus.Status = STATUS_END_OF_FILE;
            Data->IoStatus.Information = 0;
        }

        if (FlagOn(FltObjects->FileObject->Flags, FO_SYNCHRONOUS_IO) && copyLen > 0) {
            FltObjects->FileObject->CurrentByteOffset.QuadPart = reqOffset + (LONGLONG)copyLen;
        }

        InterlockedIncrement64(&gAlignedBounceCount);
        FltFreePoolAlignedWithTag(FltObjects->Instance, bounceBuf, HYDRANT_POOL_TAG);
        return FLT_PREOP_COMPLETE;
    }

    if (status == STATUS_END_OF_FILE) {
        Data->IoStatus.Status = STATUS_END_OF_FILE;
        Data->IoStatus.Information = 0;
        FltFreePoolAlignedWithTag(FltObjects->Instance, bounceBuf, HYDRANT_POOL_TAG);
        return FLT_PREOP_COMPLETE;
    }

    /* Fall back cleanly if the underlying aligned read failed for another reason. */
    FltFreePoolAlignedWithTag(FltObjects->Instance, bounceBuf, HYDRANT_POOL_TAG);
    return FLT_PREOP_SUCCESS_NO_CALLBACK;
}
