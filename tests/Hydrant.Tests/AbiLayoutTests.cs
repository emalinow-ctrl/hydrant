using Hydrant.Interop;
using Xunit;

namespace Hydrant.Tests;

public sealed unsafe class AbiLayoutTests
{
    [Fact]
    public void StructSizesAndCriticalOffsetsMatch64BitWindowsSdk()
    {
        if (IntPtr.Size != 8)
        {
            return;
        }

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

        Assert.Equal(4, sizeof(CF_HYDRATION_POLICY));
        Assert.Equal(4, sizeof(CF_POPULATION_POLICY));
        Assert.Equal(24, sizeof(CF_SYNC_POLICIES));
        Assert.Equal(20, CfAbi.Off(&sp, &sp.PlaceholderManagement));

        Assert.Equal(72, sizeof(CF_SYNC_REGISTRATION));
        Assert.Equal(8, CfAbi.Off(&sr, &sr.ProviderName));
        Assert.Equal(32, CfAbi.Off(&sr, &sr.SyncRootIdentityLength));
        Assert.Equal(40, CfAbi.Off(&sr, &sr.FileIdentity));
        Assert.Equal(52, CfAbi.Off(&sr, &sr.ProviderId));

        Assert.Equal(40, sizeof(FILE_BASIC_INFO));
        Assert.Equal(48, sizeof(CF_FS_METADATA));
        Assert.Equal(40, CfAbi.Off(&fm, &fm.FileSize));

        Assert.Equal(88, sizeof(CF_PLACEHOLDER_CREATE_INFO));
        Assert.Equal(8, CfAbi.Off(&pci, &pci.FsMetadata));
        Assert.Equal(56, CfAbi.Off(&pci, &pci.FileIdentity));
        Assert.Equal(68, CfAbi.Off(&pci, &pci.Flags));
        Assert.Equal(72, CfAbi.Off(&pci, &pci.Result));
        Assert.Equal(80, CfAbi.Off(&pci, &pci.CreateUsn));

        Assert.Equal(16, sizeof(CF_CALLBACK_REGISTRATION));
        Assert.Equal(8, CfAbi.Off(&cbr, &cbr.Callback));

        Assert.Equal(48, sizeof(CF_PROCESS_INFO));
        Assert.Equal(8, CfAbi.Off(&pi, &pi.ImagePath));
        Assert.Equal(40, CfAbi.Off(&pi, &pi.SessionId));

        Assert.Equal(152, sizeof(CF_CALLBACK_INFO));
        Assert.Equal(8, CfAbi.Off(&cbi, &cbi.ConnectionKey));
        Assert.Equal(40, CfAbi.Off(&cbi, &cbi.VolumeSerialNumber));
        Assert.Equal(80, CfAbi.Off(&cbi, &cbi.FileSize));
        Assert.Equal(104, CfAbi.Off(&cbi, &cbi.NormalizedPath));
        Assert.Equal(112, CfAbi.Off(&cbi, &cbi.TransferKey));
        Assert.Equal(120, CfAbi.Off(&cbi, &cbi.PriorityHint));
        Assert.Equal(128, CfAbi.Off(&cbi, &cbi.CorrelationVector));
        Assert.Equal(136, CfAbi.Off(&cbi, &cbi.ProcessInfo));
        Assert.Equal(144, CfAbi.Off(&cbi, &cbi.RequestKey));

        Assert.Equal(64, sizeof(CF_CALLBACK_PARAMETERS));
        Assert.Equal(8, CfAbi.Off(&cbp, &cbp.Cancel));
        Assert.Equal(16, CfAbi.Off(&cbp, &cbp.Cancel.FetchData.FileOffset));
        Assert.Equal(24, CfAbi.Off(&cbp, &cbp.Cancel.FetchData.Length));
        Assert.Equal(8, CfAbi.Off(&cbp, &cbp.FetchData));
        Assert.Equal(16, CfAbi.Off(&cbp, &cbp.FetchData.RequiredFileOffset));
        Assert.Equal(56, CfAbi.Off(&cbp, &cbp.FetchData.LastDehydrationReason));

        Assert.Equal(48, sizeof(CF_OPERATION_INFO));
        Assert.Equal(8, CfAbi.Off(&coi, &coi.ConnectionKey));
        Assert.Equal(16, CfAbi.Off(&coi, &coi.TransferKey));
        Assert.Equal(40, CfAbi.Off(&coi, &coi.RequestKey));

        Assert.Equal(48, sizeof(CF_OPERATION_PARAMETERS));
        Assert.Equal(8, CfAbi.Off(&cop, &cop.TransferData));
        Assert.Equal(12, CfAbi.Off(&cop, &cop.TransferData.CompletionStatus));
        Assert.Equal(16, CfAbi.Off(&cop, &cop.TransferData.Buffer));
        Assert.Equal(24, CfAbi.Off(&cop, &cop.TransferData.Offset));
        Assert.Equal(32, CfAbi.Off(&cop, &cop.TransferData.Length));

        Assert.Equal(40u, CfAbi.TransferDataParamSize);
        Assert.Equal(48u, CfAbi.RetrieveDataParamSize);
        Assert.Equal(32u, CfAbi.AckDataParamSize);
        Assert.Equal(32u, CfAbi.AckDehydrateParamSize);

        Assert.Equal(64, sizeof(CF_PLACEHOLDER_STANDARD_INFO));
        Assert.Equal(32, CfAbi.Off(&psi, &psi.PinState));
        Assert.Equal(36, CfAbi.Off(&psi, &psi.InSyncState));
        Assert.Equal(40, CfAbi.Off(&psi, &psi.FileId));
        Assert.Equal(56, CfAbi.Off(&psi, &psi.FileIdentityLength));
        Assert.Equal(60, CfAbi.Off(&psi, &psi.FileIdentityFirstByte));
    }

    [Fact]
    public void DumpAbiLayoutEmitsDeterministicKeyValuePairs()
    {
        var lines = CfAbi.DumpAbiLayout();
        Assert.Contains("paramsize.TransferData=40", lines);
        Assert.Contains("sizeof.CF_CALLBACK_INFO=152", lines);
        Assert.Contains("sizeof.CF_OPERATION_PARAMETERS=48", lines);
        Assert.All(lines, line => Assert.Contains('=', line));
    }
}
