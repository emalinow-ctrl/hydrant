using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Hydrant.Core;
using Hydrant.Interop;
using Xunit;

namespace Hydrant.Tests;

public sealed unsafe class WindowsLiveIntegrationTests
{
    [Fact]
    public void LiveCfApiRegisterCreateInspectAndUnregisterWhenSupported()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
        {
            return;
        }

        string syncRoot = Path.Combine(Path.GetTempPath(), $"hydrant-live-{Guid.NewGuid():N}");
        Directory.CreateDirectory(syncRoot);
        bool registered = false;

        try
        {
            byte[] syncRootId = Encoding.UTF8.GetBytes("hydrant-ci-probe");
            fixed (char* namePtr = "HydrantTest")
            fixed (char* verPtr = "0.1.0")
            fixed (byte* idPtr = syncRootId)
            {
                var reg = new CF_SYNC_REGISTRATION
                {
                    StructSize = (uint)sizeof(CF_SYNC_REGISTRATION),
                    ProviderName = namePtr,
                    ProviderVersion = verPtr,
                    SyncRootIdentity = idPtr,
                    SyncRootIdentityLength = (uint)syncRootId.Length,
                    ProviderId = new Guid("8F22C0A4-E355-43D0-A1E7-5A7C49C9E001"),
                };
                var policies = new CF_SYNC_POLICIES
                {
                    StructSize = (uint)sizeof(CF_SYNC_POLICIES),
                    Hydration = new CF_HYDRATION_POLICY
                    {
                        Primary = CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_PARTIAL,
                        Modifier = CF_HYDRATION_POLICY_MODIFIER.CF_HYDRATION_POLICY_MODIFIER_AUTO_DEHYDRATION_ALLOWED,
                    },
                    Population = new CF_POPULATION_POLICY
                    {
                        Primary = CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_ALWAYS_FULL,
                    },
                };

                int hr = CfNative.CfRegisterSyncRoot(
                    syncRoot,
                    &reg,
                    &policies,
                    CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT |
                    CF_REGISTER_FLAGS.CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT);

                if (hr < 0)
                {
                    // Windows Server runners may disable cldflt.sys or use a non-NTFS volume.
                    return;
                }
                registered = true;
            }

            byte[] payload = Encoding.UTF8.GetBytes("hello-cfapi");
            byte[] idBlob = FileIdentityCodec.Encode(payload.Length, SHA256.HashData(payload));
            long fileTime = DateTime.UtcNow.ToFileTimeUtc();

            fixed (char* fileNamePtr = "probe.txt")
            fixed (byte* fileIdPtr = idBlob)
            {
                var info = new CF_PLACEHOLDER_CREATE_INFO
                {
                    RelativeFileName = fileNamePtr,
                    FsMetadata = new CF_FS_METADATA
                    {
                        BasicInfo = new FILE_BASIC_INFO
                        {
                            CreationTime = fileTime,
                            LastAccessTime = fileTime,
                            LastWriteTime = fileTime,
                            ChangeTime = fileTime,
                            FileAttributes = 0x80,
                        },
                        FileSize = payload.Length,
                    },
                    FileIdentity = fileIdPtr,
                    FileIdentityLength = (uint)idBlob.Length,
                    Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC,
                };

                int createHr = CfNative.CfCreatePlaceholders(
                    syncRoot,
                    &info,
                    1,
                    CF_CREATE_FLAGS.CF_CREATE_FLAG_STOP_ON_ERROR,
                    out uint processed);
                Assert.True(createHr >= 0, $"CfCreatePlaceholders failed: 0x{unchecked((uint)createHr):X8}");
                Assert.Equal(1u, processed);
            }

            string placeholderPath = Path.Combine(syncRoot, "probe.txt");
            Assert.True(File.Exists(placeholderPath));

            nint handle = Kernel32Native.CreateFileW(
                placeholderPath,
                Kernel32Native.FILE_READ_ATTRIBUTES,
                Kernel32Native.FILE_SHARE_READ | Kernel32Native.FILE_SHARE_WRITE | Kernel32Native.FILE_SHARE_DELETE,
                null,
                Kernel32Native.OPEN_EXISTING,
                Kernel32Native.FILE_FLAG_OPEN_REPARSE_POINT,
                0);
            Assert.NotEqual(Kernel32Native.InvalidHandleValue, handle);
            try
            {
                byte[] buf = new byte[512];
                fixed (byte* bufPtr = buf)
                {
                    int infoHr = CfNative.CfGetPlaceholderInfo(
                        handle,
                        CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_STANDARD,
                        bufPtr,
                        (uint)buf.Length,
                        out uint returned);
                    Assert.True(infoHr >= 0, $"CfGetPlaceholderInfo failed: 0x{unchecked((uint)infoHr):X8}");
                    Assert.True(returned >= (uint)sizeof(CF_PLACEHOLDER_STANDARD_INFO));
                    var std = *(CF_PLACEHOLDER_STANDARD_INFO*)bufPtr;
                    Assert.Equal(0L, std.OnDiskDataSize);
                    Assert.Equal(CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, std.InSyncState);
                    Assert.Equal((uint)FileIdentityCodec.EncodedLength, std.FileIdentityLength);
                }
            }
            finally
            {
                Kernel32Native.CloseHandle(handle);
            }
        }
        finally
        {
            if (registered)
            {
                CfNative.CfUnregisterSyncRoot(syncRoot);
            }
            if (Directory.Exists(syncRoot))
            {
                Directory.Delete(syncRoot, recursive: true);
            }
        }
    }
}
