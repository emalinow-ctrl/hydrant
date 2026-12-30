#define WIN32_LEAN_AND_MEAN
#define WIN32_NO_STATUS
#include <windows.h>
#undef WIN32_NO_STATUS
typedef LONG NTSTATUS;
#include <ntstatus.h>
#include <cfapi.h>
#include <cstddef>
#include <cstdio>

#define HYDRANT_OP_PARAM_SIZE(member) \
    (offsetof(CF_OPERATION_PARAMETERS, member) + sizeof(static_cast<CF_OPERATION_PARAMETERS*>(nullptr)->member))

int main()
{
    std::printf("sizeof.CF_HYDRATION_POLICY=%zu\n", sizeof(CF_HYDRATION_POLICY));
    std::printf("sizeof.CF_POPULATION_POLICY=%zu\n", sizeof(CF_POPULATION_POLICY));
    std::printf("sizeof.CF_SYNC_POLICIES=%zu\n", sizeof(CF_SYNC_POLICIES));
    std::printf("offsetof.CF_SYNC_POLICIES.PlaceholderManagement=%zu\n", offsetof(CF_SYNC_POLICIES, PlaceholderManagement));

    std::printf("sizeof.CF_SYNC_REGISTRATION=%zu\n", sizeof(CF_SYNC_REGISTRATION));
    std::printf("offsetof.CF_SYNC_REGISTRATION.ProviderName=%zu\n", offsetof(CF_SYNC_REGISTRATION, ProviderName));
    std::printf("offsetof.CF_SYNC_REGISTRATION.SyncRootIdentityLength=%zu\n", offsetof(CF_SYNC_REGISTRATION, SyncRootIdentityLength));
    std::printf("offsetof.CF_SYNC_REGISTRATION.FileIdentity=%zu\n", offsetof(CF_SYNC_REGISTRATION, FileIdentity));
    std::printf("offsetof.CF_SYNC_REGISTRATION.ProviderId=%zu\n", offsetof(CF_SYNC_REGISTRATION, ProviderId));

    std::printf("sizeof.FILE_BASIC_INFO=%zu\n", sizeof(FILE_BASIC_INFO));
    std::printf("sizeof.CF_FS_METADATA=%zu\n", sizeof(CF_FS_METADATA));
    std::printf("offsetof.CF_FS_METADATA.FileSize=%zu\n", offsetof(CF_FS_METADATA, FileSize));

    std::printf("sizeof.CF_PLACEHOLDER_CREATE_INFO=%zu\n", sizeof(CF_PLACEHOLDER_CREATE_INFO));
    std::printf("offsetof.CF_PLACEHOLDER_CREATE_INFO.FsMetadata=%zu\n", offsetof(CF_PLACEHOLDER_CREATE_INFO, FsMetadata));
    std::printf("offsetof.CF_PLACEHOLDER_CREATE_INFO.FileIdentity=%zu\n", offsetof(CF_PLACEHOLDER_CREATE_INFO, FileIdentity));
    std::printf("offsetof.CF_PLACEHOLDER_CREATE_INFO.Flags=%zu\n", offsetof(CF_PLACEHOLDER_CREATE_INFO, Flags));
    std::printf("offsetof.CF_PLACEHOLDER_CREATE_INFO.Result=%zu\n", offsetof(CF_PLACEHOLDER_CREATE_INFO, Result));
    std::printf("offsetof.CF_PLACEHOLDER_CREATE_INFO.CreateUsn=%zu\n", offsetof(CF_PLACEHOLDER_CREATE_INFO, CreateUsn));

    std::printf("sizeof.CF_CALLBACK_REGISTRATION=%zu\n", sizeof(CF_CALLBACK_REGISTRATION));
    std::printf("offsetof.CF_CALLBACK_REGISTRATION.Callback=%zu\n", offsetof(CF_CALLBACK_REGISTRATION, Callback));

    std::printf("sizeof.CF_PROCESS_INFO=%zu\n", sizeof(CF_PROCESS_INFO));
    std::printf("offsetof.CF_PROCESS_INFO.ImagePath=%zu\n", offsetof(CF_PROCESS_INFO, ImagePath));
    std::printf("offsetof.CF_PROCESS_INFO.SessionId=%zu\n", offsetof(CF_PROCESS_INFO, SessionId));

    std::printf("sizeof.CF_CALLBACK_INFO=%zu\n", sizeof(CF_CALLBACK_INFO));
    std::printf("offsetof.CF_CALLBACK_INFO.ConnectionKey=%zu\n", offsetof(CF_CALLBACK_INFO, ConnectionKey));
    std::printf("offsetof.CF_CALLBACK_INFO.VolumeSerialNumber=%zu\n", offsetof(CF_CALLBACK_INFO, VolumeSerialNumber));
    std::printf("offsetof.CF_CALLBACK_INFO.FileSize=%zu\n", offsetof(CF_CALLBACK_INFO, FileSize));
    std::printf("offsetof.CF_CALLBACK_INFO.NormalizedPath=%zu\n", offsetof(CF_CALLBACK_INFO, NormalizedPath));
    std::printf("offsetof.CF_CALLBACK_INFO.TransferKey=%zu\n", offsetof(CF_CALLBACK_INFO, TransferKey));
    std::printf("offsetof.CF_CALLBACK_INFO.PriorityHint=%zu\n", offsetof(CF_CALLBACK_INFO, PriorityHint));
    std::printf("offsetof.CF_CALLBACK_INFO.CorrelationVector=%zu\n", offsetof(CF_CALLBACK_INFO, CorrelationVector));
    std::printf("offsetof.CF_CALLBACK_INFO.ProcessInfo=%zu\n", offsetof(CF_CALLBACK_INFO, ProcessInfo));
    std::printf("offsetof.CF_CALLBACK_INFO.RequestKey=%zu\n", offsetof(CF_CALLBACK_INFO, RequestKey));

    std::printf("sizeof.CF_CALLBACK_PARAMETERS=%zu\n", sizeof(CF_CALLBACK_PARAMETERS));
    std::printf("offsetof.CF_CALLBACK_PARAMETERS.Cancel=%zu\n", offsetof(CF_CALLBACK_PARAMETERS, Cancel));
    std::printf("offsetof.CF_CALLBACK_PARAMETERS.Cancel.FetchData.FileOffset=%zu\n", offsetof(CF_CALLBACK_PARAMETERS, Cancel.FetchData.FileOffset));
    std::printf("offsetof.CF_CALLBACK_PARAMETERS.Cancel.FetchData.Length=%zu\n", offsetof(CF_CALLBACK_PARAMETERS, Cancel.FetchData.Length));
    std::printf("offsetof.CF_CALLBACK_PARAMETERS.FetchData=%zu\n", offsetof(CF_CALLBACK_PARAMETERS, FetchData));
    std::printf("offsetof.CF_CALLBACK_PARAMETERS.FetchData.RequiredFileOffset=%zu\n", offsetof(CF_CALLBACK_PARAMETERS, FetchData.RequiredFileOffset));
    std::printf("offsetof.CF_CALLBACK_PARAMETERS.FetchData.LastDehydrationReason=%zu\n", offsetof(CF_CALLBACK_PARAMETERS, FetchData.LastDehydrationReason));

    std::printf("sizeof.CF_OPERATION_INFO=%zu\n", sizeof(CF_OPERATION_INFO));
    std::printf("offsetof.CF_OPERATION_INFO.ConnectionKey=%zu\n", offsetof(CF_OPERATION_INFO, ConnectionKey));
    std::printf("offsetof.CF_OPERATION_INFO.TransferKey=%zu\n", offsetof(CF_OPERATION_INFO, TransferKey));
    std::printf("offsetof.CF_OPERATION_INFO.RequestKey=%zu\n", offsetof(CF_OPERATION_INFO, RequestKey));

    std::printf("sizeof.CF_OPERATION_PARAMETERS=%zu\n", sizeof(CF_OPERATION_PARAMETERS));
    std::printf("offsetof.CF_OPERATION_PARAMETERS.TransferData=%zu\n", offsetof(CF_OPERATION_PARAMETERS, TransferData));
    std::printf("offsetof.CF_OPERATION_PARAMETERS.TransferData.CompletionStatus=%zu\n", offsetof(CF_OPERATION_PARAMETERS, TransferData.CompletionStatus));
    std::printf("offsetof.CF_OPERATION_PARAMETERS.TransferData.Buffer=%zu\n", offsetof(CF_OPERATION_PARAMETERS, TransferData.Buffer));
    std::printf("offsetof.CF_OPERATION_PARAMETERS.TransferData.Offset=%zu\n", offsetof(CF_OPERATION_PARAMETERS, TransferData.Offset));
    std::printf("offsetof.CF_OPERATION_PARAMETERS.TransferData.Length=%zu\n", offsetof(CF_OPERATION_PARAMETERS, TransferData.Length));
    std::printf("paramsize.TransferData=%zu\n", static_cast<std::size_t>(HYDRANT_OP_PARAM_SIZE(TransferData)));
    std::printf("paramsize.RetrieveData=%zu\n", static_cast<std::size_t>(HYDRANT_OP_PARAM_SIZE(RetrieveData)));
    std::printf("paramsize.AckData=%zu\n", static_cast<std::size_t>(HYDRANT_OP_PARAM_SIZE(AckData)));
    std::printf("paramsize.TransferPlaceholders=%zu\n", static_cast<std::size_t>(HYDRANT_OP_PARAM_SIZE(TransferPlaceholders)));
    std::printf("paramsize.AckDehydrate=%zu\n", static_cast<std::size_t>(HYDRANT_OP_PARAM_SIZE(AckDehydrate)));
    std::printf("offsetof.CF_CALLBACK_PARAMETERS.ValidateData=%zu\n", offsetof(CF_CALLBACK_PARAMETERS, ValidateData));
    std::printf("offsetof.CF_CALLBACK_PARAMETERS.FetchPlaceholders=%zu\n", offsetof(CF_CALLBACK_PARAMETERS, FetchPlaceholders));
    std::printf("offsetof.CF_CALLBACK_PARAMETERS.CloseCompletion=%zu\n", offsetof(CF_CALLBACK_PARAMETERS, CloseCompletion));
    std::printf("offsetof.CF_CALLBACK_PARAMETERS.RenameCompletion=%zu\n", offsetof(CF_CALLBACK_PARAMETERS, RenameCompletion));
    std::printf("offsetof.CF_CALLBACK_PARAMETERS.RenameCompletion.SourcePath=%zu\n", offsetof(CF_CALLBACK_PARAMETERS, RenameCompletion.SourcePath));
    std::printf("offsetof.CF_OPERATION_PARAMETERS.TransferPlaceholders=%zu\n", offsetof(CF_OPERATION_PARAMETERS, TransferPlaceholders));

    std::printf("sizeof.CF_FILE_RANGE=%zu\n", sizeof(CF_FILE_RANGE));
    std::printf("sizeof.CF_PLACEHOLDER_STANDARD_INFO=%zu\n", sizeof(CF_PLACEHOLDER_STANDARD_INFO));
    std::printf("offsetof.CF_PLACEHOLDER_STANDARD_INFO.PinState=%zu\n", offsetof(CF_PLACEHOLDER_STANDARD_INFO, PinState));
    std::printf("offsetof.CF_PLACEHOLDER_STANDARD_INFO.InSyncState=%zu\n", offsetof(CF_PLACEHOLDER_STANDARD_INFO, InSyncState));
    std::printf("offsetof.CF_PLACEHOLDER_STANDARD_INFO.FileId=%zu\n", offsetof(CF_PLACEHOLDER_STANDARD_INFO, FileId));
    std::printf("offsetof.CF_PLACEHOLDER_STANDARD_INFO.FileIdentityLength=%zu\n", offsetof(CF_PLACEHOLDER_STANDARD_INFO, FileIdentityLength));
    std::printf("offsetof.CF_PLACEHOLDER_STANDARD_INFO.FileIdentity=%zu\n", offsetof(CF_PLACEHOLDER_STANDARD_INFO, FileIdentity));

    std::printf("enum.CF_HYDRATION_POLICY_PARTIAL=%u\n", static_cast<unsigned>(CF_HYDRATION_POLICY_PARTIAL));
    std::printf("enum.CF_HYDRATION_POLICY_MODIFIER_AUTO_DEHYDRATION_ALLOWED=%u\n", static_cast<unsigned>(CF_HYDRATION_POLICY_MODIFIER_AUTO_DEHYDRATION_ALLOWED));
    std::printf("enum.CF_CONNECT_FLAG_BLOCK_SELF_IMPLICIT_HYDRATION=%u\n", static_cast<unsigned>(CF_CONNECT_FLAG_BLOCK_SELF_IMPLICIT_HYDRATION));
    std::printf("enum.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA=%u\n", static_cast<unsigned>(CF_CALLBACK_TYPE_CANCEL_FETCH_DATA));
    std::printf("enum.CF_CALLBACK_TYPE_NOTIFY_DEHYDRATE=%u\n", static_cast<unsigned>(CF_CALLBACK_TYPE_NOTIFY_DEHYDRATE));
    std::printf("enum.CF_CALLBACK_DEHYDRATION_REASON_USER_MANUAL=%u\n", static_cast<unsigned>(CF_CALLBACK_DEHYDRATION_REASON_USER_MANUAL));
    std::printf("enum.CF_CALLBACK_DEHYDRATION_REASON_SYSTEM_LOW_SPACE=%u\n", static_cast<unsigned>(CF_CALLBACK_DEHYDRATION_REASON_SYSTEM_LOW_SPACE));
    std::printf("enum.CF_CALLBACK_DEHYDRATION_REASON_SYSTEM_INACTIVITY=%u\n", static_cast<unsigned>(CF_CALLBACK_DEHYDRATION_REASON_SYSTEM_INACTIVITY));
    std::printf("enum.CF_CALLBACK_DEHYDRATION_REASON_SYSTEM_OS_UPGRADE=%u\n", static_cast<unsigned>(CF_CALLBACK_DEHYDRATION_REASON_SYSTEM_OS_UPGRADE));
    std::printf("enum.CF_OPERATION_TYPE_TRANSFER_DATA=%u\n", static_cast<unsigned>(CF_OPERATION_TYPE_TRANSFER_DATA));
    std::printf("enum.CF_OPERATION_TYPE_ACK_DEHYDRATE=%u\n", static_cast<unsigned>(CF_OPERATION_TYPE_ACK_DEHYDRATE));
    std::printf("enum.CF_PLACEHOLDER_STATE_PARTIALLY_ON_DISK=%u\n", static_cast<unsigned>(CF_PLACEHOLDER_STATE_PARTIALLY_ON_DISK));

    // Compile-time guard verifying critical NTSTATUS values used by Hydrant.Core.CloudStatus
    static_assert(static_cast<unsigned>(STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE) == 0xC000CF11u, "STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE");
    static_assert(static_cast<unsigned>(STATUS_CLOUD_FILE_UNSUCCESSFUL) == 0xC000CF12u, "STATUS_CLOUD_FILE_UNSUCCESSFUL");
    static_assert(static_cast<unsigned>(STATUS_CLOUD_FILE_INVALID_REQUEST) == 0xC000CF0Bu, "STATUS_CLOUD_FILE_INVALID_REQUEST");
    static_assert(static_cast<unsigned>(STATUS_CLOUD_FILE_REQUEST_CANCELED) == 0xC000CF1Bu, "STATUS_CLOUD_FILE_REQUEST_CANCELED");
    static_assert(static_cast<unsigned>(STATUS_CLOUD_FILE_REQUEST_ABORTED) == 0xC000CF16u, "STATUS_CLOUD_FILE_REQUEST_ABORTED");
    static_assert(static_cast<unsigned>(STATUS_CLOUD_FILE_DEHYDRATION_DISALLOWED) == 0xC000CF20u, "STATUS_CLOUD_FILE_DEHYDRATION_DISALLOWED");
    static_assert(static_cast<unsigned>(STATUS_CLOUD_FILE_VALIDATION_FAILED) == 0xC000CF0Eu, "STATUS_CLOUD_FILE_VALIDATION_FAILED");
    static_assert(static_cast<unsigned>(STATUS_CLOUD_FILE_ACCESS_DENIED) == 0xC000CF18u, "STATUS_CLOUD_FILE_ACCESS_DENIED");
    return 0;
}
