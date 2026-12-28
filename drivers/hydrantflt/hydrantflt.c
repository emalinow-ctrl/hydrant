/*
 * hydrantflt.c
 *
 * Experimental Windows File System Minifilter layered above cldflt.sys
 * (Altitude 180501 > cldflt.sys 180451).
 *
 * Purpose:
 *   Work around Microsoft cldflt.sys Win32 Error 327 (STATUS_INVALID_OFFSET_ALIGNMENT)
 *   and Win32 Error 379 (ERROR_CLOUD_FILE_NOT_SUPPORTED) on persistent
 *   CF_HYDRATION_POLICY_PARTIAL / PROGRESSIVE cloud placeholders when callers issue
 *   unaligned cached reads crossing hydrated/unhydrated boundaries.
 *
 * Strategy:
 *   1. PostCreate attaches a small FLT_STREAM_CONTEXT only to Cloud Files placeholders
 *      (FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS or IO_REPARSE_TAG_CLOUD*). All other files
 *      on the system take a zero-allocation pass-through path.
 *   2. PreRead intercepts unaligned cached reads (PASSIVE_LEVEL, non-paging, non-nocache)
 *      on marked cloud placeholders:
 *        - Fast I/O is converted to IRP_MJ_READ via FLT_PREOP_DISALLOW_FASTIO.
 *        - IRP_MJ_READ is rounded to 4 KB boundaries and re-issued strictly below our
 *          instance via FltReadFile (hitting cldflt.sys with a 4 KB-aligned request).
 *        - The exact requested sub-range is copied into the caller's buffer and the
 *          original IRP is completed with FLT_PREOP_COMPLETE.
 */

#include <fltKernel.h>
#include <dontuse.h>
#include <suppress.h>

#pragma prefast(disable:__WARNING_ENCODE_MEMBER_FUNCTION_POINTER, "Not valid for kernel mode drivers")

#define HYDRANT_POOL_TAG            'rdyH'
#define HYDRANT_PAGE_SIZE           4096ULL
#define HYDRANT_PAGE_MASK           (HYDRANT_PAGE_SIZE - 1ULL)
#define HYDRANT_MAX_BOUNCE_BYTES    (4U * 1024U * 1024U) /* 4 MiB bounce cap */

/* Cloud Files reparse tag family: 0x9000001A .. 0x9000F01A */
#ifndef IO_REPARSE_TAG_CLOUD_MASK
#define IO_REPARSE_TAG_CLOUD_MASK   0x0000F000UL
#endif
#ifndef IO_REPARSE_TAG_CLOUD
#define IO_REPARSE_TAG_CLOUD        0x9000001AUL
#endif
#ifndef FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
#define FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS 0x00400000UL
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

static FLT_POSTOP_CALLBACK_STATUS HydrantPostCreate(
    _Inout_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _In_opt_ PVOID CompletionContext,
    _In_ FLT_POST_OPERATION_FLAGS Flags);

static FLT_PREOP_CALLBACK_STATUS HydrantPreRead(
    _Inout_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _Flt_CompletionContext_Outptr_ PVOID *CompletionContext);

static BOOLEAN IsCloudReparseTag(_In_ ULONG Tag)
{
    return ((Tag & ~IO_REPARSE_TAG_CLOUD_MASK) == IO_REPARSE_TAG_CLOUD);
}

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
        IRP_MJ_CREATE,
        0,
        NULL,
        HydrantPostCreate
    },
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

static FLT_POSTOP_CALLBACK_STATUS HydrantPostCreate(
    _Inout_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _In_opt_ PVOID CompletionContext,
    _In_ FLT_POST_OPERATION_FLAGS Flags)
{
    NTSTATUS status;
    BOOLEAN isDir = FALSE;
    FILE_ATTRIBUTE_TAG_INFORMATION tagInfo;
    PHYDRANT_STREAM_CONTEXT ctx = NULL;
    PHYDRANT_STREAM_CONTEXT existing = NULL;

    UNREFERENCED_PARAMETER(CompletionContext);

    if (FlagOn(Flags, FLTFL_POST_OPERATION_DRAINING) ||
        !NT_SUCCESS(Data->IoStatus.Status) ||
        Data->IoStatus.Status == STATUS_REPARSE ||
        FltObjects->FileObject == NULL) {
        return FLT_POSTOP_FINISHED_PROCESSING;
    }

    if (KeGetCurrentIrql() != PASSIVE_LEVEL) {
        return FLT_POSTOP_FINISHED_PROCESSING;
    }

    status = FltIsDirectory(FltObjects->FileObject, FltObjects->Instance, &isDir);
    if (!NT_SUCCESS(status) || isDir) {
        return FLT_POSTOP_FINISHED_PROCESSING;
    }

    /* If we already tagged this stream, nothing to do. */
    status = FltGetStreamContext(FltObjects->Instance, FltObjects->FileObject, (PFLT_CONTEXT *)&existing);
    if (NT_SUCCESS(status)) {
        FltReleaseContext(existing);
        return FLT_POSTOP_FINISHED_PROCESSING;
    }

    RtlZeroMemory(&tagInfo, sizeof(tagInfo));
    status = FltQueryInformationFile(
        FltObjects->Instance,
        FltObjects->FileObject,
        &tagInfo,
        sizeof(tagInfo),
        FileAttributeTagInformation,
        NULL);
    if (!NT_SUCCESS(status)) {
        return FLT_POSTOP_FINISHED_PROCESSING;
    }

    if (!FlagOn(tagInfo.FileAttributes, FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS) &&
        !IsCloudReparseTag(tagInfo.ReparseTag)) {
        return FLT_POSTOP_FINISHED_PROCESSING;
    }

    status = FltAllocateContext(
        gFilterHandle,
        FLT_STREAM_CONTEXT,
        sizeof(HYDRANT_STREAM_CONTEXT),
        PagedPool,
        (PFLT_CONTEXT *)&ctx);
    if (!NT_SUCCESS(status)) {
        return FLT_POSTOP_FINISHED_PROCESSING;
    }

    ctx->IsCloudPlaceholder = TRUE;
    status = FltSetStreamContext(
        FltObjects->Instance,
        FltObjects->FileObject,
        FLT_SET_CONTEXT_KEEP_IF_EXISTS,
        ctx,
        NULL);
    FltReleaseContext(ctx);
    UNREFERENCED_PARAMETER(status);

    return FLT_POSTOP_FINISHED_PROCESSING;
}

static FLT_PREOP_CALLBACK_STATUS HydrantPreRead(
    _Inout_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _Flt_CompletionContext_Outptr_ PVOID *CompletionContext)
{
    PFLT_IO_PARAMETER_BLOCK iopb = Data->Iopb;
    PHYDRANT_STREAM_CONTEXT ctx = NULL;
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
    ULONG bytesRead = 0;
    ULONG copyLen = 0;

    *CompletionContext = NULL;

    /* Never touch paging I/O or non-cached I/O (already aligned or under MM locks). */
    if (FlagOn(iopb->IrpFlags, IRP_PAGING_IO | IRP_SYNCHRONOUS_PAGING_IO | IRP_NOCACHE)) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    reqLen = iopb->Parameters.Read.Length;
    if (reqLen == 0 || reqLen > HYDRANT_MAX_BOUNCE_BYTES) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    /* Fast check: only act on streams we tagged as Cloud Files placeholders. */
    status = FltGetStreamContext(FltObjects->Instance, FltObjects->FileObject, (PFLT_CONTEXT *)&ctx);
    if (!NT_SUCCESS(status)) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    if (!ctx->IsCloudPlaceholder) {
        FltReleaseContext(ctx);
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    reqOffset = iopb->Parameters.Read.ByteOffset.QuadPart;
    if (reqOffset < 0 ||
        (iopb->Parameters.Read.ByteOffset.LowPart == FILE_USE_FILE_POINTER_POSITION &&
         iopb->Parameters.Read.ByteOffset.HighPart == -1)) {
        reqOffset = FltObjects->FileObject->CurrentByteOffset.QuadPart;
    }

    /* Already 4 KB aligned on both offset and length -> pass straight to cldflt.sys. */
    if (((ULONGLONG)reqOffset & HYDRANT_PAGE_MASK) == 0 &&
        ((ULONGLONG)reqLen & HYDRANT_PAGE_MASK) == 0) {
        FltReleaseContext(ctx);
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    /* Convert Fast I/O unaligned reads into standard IRP_MJ_READ so we can issue FltReadFile safely. */
    if (FLT_IS_FASTIO_OPERATION(Data)) {
        FltReleaseContext(ctx);
        return FLT_PREOP_DISALLOW_FASTIO;
    }

    if (KeGetCurrentIrql() != PASSIVE_LEVEL) {
        FltReleaseContext(ctx);
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    alignedStart = (ULONGLONG)reqOffset & ~HYDRANT_PAGE_MASK;
    headPad = (ULONG)((ULONGLONG)reqOffset - alignedStart);
    alignedEnd = ((ULONGLONG)reqOffset + (ULONGLONG)reqLen + HYDRANT_PAGE_MASK) & ~HYDRANT_PAGE_MASK;
    alignedSpan = alignedEnd - alignedStart;
    if (alignedSpan == 0 || alignedSpan > (HYDRANT_MAX_BOUNCE_BYTES + (2ULL * HYDRANT_PAGE_SIZE))) {
        FltReleaseContext(ctx);
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }
    alignedLen = (ULONG)alignedSpan;

    /* Lock caller's buffer before allocating or reading. */
    if (iopb->Parameters.Read.MdlAddress != NULL) {
        callerBuf = MmGetSystemAddressForMdlSafe(
            iopb->Parameters.Read.MdlAddress,
            NormalPagePriority | MdlMappingNoExecute);
    } else {
        status = FltLockUserBuffer(Data);
        if (NT_SUCCESS(status) && iopb->Parameters.Read.MdlAddress != NULL) {
            callerBuf = MmGetSystemAddressForMdlSafe(
                iopb->Parameters.Read.MdlAddress,
                NormalPagePriority | MdlMappingNoExecute);
        } else {
            callerBuf = iopb->Parameters.Read.ReadBuffer;
        }
    }

    if (callerBuf == NULL) {
        FltReleaseContext(ctx);
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    bounceBuf = FltAllocatePoolAlignedWithTag(
        FltObjects->Instance,
        PagedPool,
        alignedLen,
        HYDRANT_POOL_TAG);
    if (bounceBuf == NULL) {
        FltReleaseContext(ctx);
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    readOffset.QuadPart = (LONGLONG)alignedStart;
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

    if (NT_SUCCESS(status)) {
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
        FltReleaseContext(ctx);
        return FLT_PREOP_COMPLETE;
    }

    if (status == STATUS_END_OF_FILE) {
        Data->IoStatus.Status = STATUS_END_OF_FILE;
        Data->IoStatus.Information = 0;
        FltFreePoolAlignedWithTag(FltObjects->Instance, bounceBuf, HYDRANT_POOL_TAG);
        FltReleaseContext(ctx);
        return FLT_PREOP_COMPLETE;
    }

    /* Fall back cleanly if the underlying aligned read failed for another reason. */
    FltFreePoolAlignedWithTag(FltObjects->Instance, bounceBuf, HYDRANT_POOL_TAG);
    FltReleaseContext(ctx);
    return FLT_PREOP_SUCCESS_NO_CALLBACK;
}
