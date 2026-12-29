using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class SecurityHardeningTests
{
    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("a/../../etc/passwd")]
    [InlineData("C:/Windows/System32/cmd.exe")]
    [InlineData(@"\\evil\share\payload.dll")]
    [InlineData("model.bin:hidden_stream")]
    [InlineData("CON")]
    [InlineData("NUL.txt")]
    [InlineData("COM1.bin")]
    [InlineData("LPT9")]
    [InlineData("trailing-dot.")]
    [InlineData("trailing-space ")]
    [InlineData("report\u202Egpj.exe")]
    [InlineData("null\0byte.bin")]
    public void PathSecurityRejectsRedTeamPayloads(string maliciousPath)
    {
        Assert.Throws<InvalidDataException>(() => PathSecurity.ValidateAndNormalizeRelativePath(maliciousPath));
    }

    [Theory]
    [InlineData("weights/model.safetensors", "weights/model.safetensors")]
    [InlineData("/sub/dir/file.bin", "sub/dir/file.bin")]
    [InlineData(@"nested\path\ok.txt", "nested/path/ok.txt")]
    public void PathSecurityAcceptsValidRelativePaths(string input, string expected)
    {
        Assert.Equal(expected, PathSecurity.ValidateAndNormalizeRelativePath(input));
    }

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("NUL.txt", "_NUL.txt")]
    [InlineData("file:ads.txt", "file_ads.txt")]
    [InlineData("report\u202Egpj.exe", "report_gpj.exe")]
    [InlineData("trailing...", "trailing")]
    public void SanitizeFileNameSegmentNeutralizesUnsafeNames(string input, string expected)
    {
        Assert.Equal(expected, PathSecurity.SanitizeFileNameSegment(input));
    }

    [Theory]
    [InlineData("https://public.example/file", "https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://public.example/file", "https://127.0.0.1:8080/internal")]
    [InlineData("https://public.example/file", "https://[::1]/secret")]
    [InlineData("https://public.example/file", "https://localhost/admin")]
    [InlineData("https://public.example/file", "https://10.0.0.5/bucket")]
    [InlineData("https://public.example/file", "https://192.168.1.1/router")]
    [InlineData("https://public.example/file", "https://172.16.0.10/db")]
    [InlineData("https://public.example/file", "http://cdn.example/downgraded")]
    [InlineData("https://public.example/file", "file:///C:/Windows/win.ini")]
    public void NetworkSecurityBlocksSsrfAndHttpsDowngradeRedirects(string origin, string target)
    {
        var ex = Assert.Throws<CloudStoreException>(() =>
            NetworkSecurity.ValidateRedirectTarget(new Uri(origin), new Uri(target)));
        Assert.Equal(CloudStatus.STATUS_CLOUD_FILE_ACCESS_DENIED, ex.CloudStatusCode);
    }

    [Theory]
    [InlineData("https://huggingface.co/gpt2/resolve/main/model.safetensors", "https://cas-bridge.xethub.hf.co/xet/blob")]
    [InlineData("http://127.0.0.1:18080/origin", "http://127.0.0.1:18081/cdn")]
    public void NetworkSecurityAllowsLegitimateRedirects(string origin, string target)
    {
        NetworkSecurity.ValidateRedirectTarget(new Uri(origin), new Uri(target));
    }

    [Fact]
    public void WindowsTokenProtectorEncryptsAndDecryptsAtRest()
    {
        const string secretJson = """{"access_token":"ya29.super-secret-token","refresh_token":"1//refresh-secret"}""";
        string stored = WindowsTokenProtector.ProtectText(secretJson);

        if (OperatingSystem.IsWindows())
        {
            Assert.StartsWith("DPAPIv1:", stored);
            Assert.DoesNotContain("ya29.super-secret-token", stored);
            Assert.DoesNotContain("1//refresh-secret", stored);
        }

        Assert.Equal(secretJson, WindowsTokenProtector.UnprotectText(stored));
        // Legacy plaintext token file still loads cleanly
        Assert.Equal(secretJson, WindowsTokenProtector.UnprotectText(secretJson));
    }

    [Fact]
    public void ValidateSyncRootPathBlocksVolumeRootAndWindowsDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.Throws<InvalidOperationException>(() => PathSecurity.ValidateSyncRootPath(@"C:\"));
        Assert.Throws<InvalidOperationException>(() => PathSecurity.ValidateSyncRootPath(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
    }
}
