using System.Runtime.InteropServices;
using System.Text;

namespace Hydrant.Core;

/// <summary>
/// Zero-dependency Windows DPAPI (<c>crypt32.dll</c> <c>CryptProtectData</c>/<c>CryptUnprotectData</c>)
/// token protector for encrypting cached OAuth tokens at rest to the current Windows user account.
/// Falls back to plaintext on non-Windows platforms.
/// </summary>
public static unsafe partial class WindowsTokenProtector
{
    private const string Prefix = "DPAPIv1:";
    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public uint cbData;
        public byte* pbData;
    }

    public static string ProtectText(string plaintext)
    {
        if (!OperatingSystem.IsWindows())
        {
            return plaintext;
        }

        byte[] input = Encoding.UTF8.GetBytes(plaintext);
        if (input.Length == 0)
        {
            return Prefix;
        }

        fixed (byte* inPtr = input)
        {
            var dataIn = new DATA_BLOB { cbData = (uint)input.Length, pbData = inPtr };
            if (!CryptProtectData(&dataIn, null, null, nint.Zero, nint.Zero, CryptProtectUiForbidden, out DATA_BLOB dataOut))
            {
                throw new InvalidOperationException($"CryptProtectData failed (Win32 error {Marshal.GetLastPInvokeError()}).");
            }
            try
            {
                byte[] protectedBytes = new byte[dataOut.cbData];
                Marshal.Copy((nint)dataOut.pbData, protectedBytes, 0, protectedBytes.Length);
                return Prefix + Convert.ToBase64String(protectedBytes);
            }
            finally
            {
                LocalFree((nint)dataOut.pbData);
            }
        }
    }

    public static string UnprotectText(string stored)
    {
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
        {
            // Backwards-compatible read of legacy plaintext token file
            return stored;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Cannot decrypt a Windows DPAPI-protected token on a non-Windows platform.");
        }

        string b64 = stored[Prefix.Length..].Trim();
        if (b64.Length == 0)
        {
            return string.Empty;
        }

        byte[] protectedBytes = Convert.FromBase64String(b64);
        fixed (byte* inPtr = protectedBytes)
        {
            var dataIn = new DATA_BLOB { cbData = (uint)protectedBytes.Length, pbData = inPtr };
            if (!CryptUnprotectData(&dataIn, null, null, nint.Zero, nint.Zero, CryptProtectUiForbidden, out DATA_BLOB dataOut))
            {
                throw new InvalidOperationException($"CryptUnprotectData failed (Win32 error {Marshal.GetLastPInvokeError()}).");
            }
            try
            {
                byte[] plainBytes = new byte[dataOut.cbData];
                Marshal.Copy((nint)dataOut.pbData, plainBytes, 0, plainBytes.Length);
                return Encoding.UTF8.GetString(plainBytes);
            }
            finally
            {
                LocalFree((nint)dataOut.pbData);
            }
        }
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(
        DATA_BLOB* pDataIn,
        char* szDataDescr,
        DATA_BLOB* pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(
        DATA_BLOB* pDataIn,
        char** ppszDataDescr,
        DATA_BLOB* pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint LocalFree(nint hMem);
}
