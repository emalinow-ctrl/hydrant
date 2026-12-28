using System.Runtime.Versioning;
using Hydrant.Core;
using Hydrant.Interop;

namespace Hydrant.Cli;

internal sealed record PlaceholderStatus(
    string Path,
    long LogicalSize,
    long OnDiskCompressedSize,
    uint Attributes,
    uint ReparseTag,
    CF_PLACEHOLDER_STATE AttributeTagState,
    bool HasStandardInfo,
    CF_PLACEHOLDER_STANDARD_INFO StandardInfo);

[SupportedOSPlatform("windows10.0.16299")]
internal static unsafe class PlaceholderInspector
{
    public static PlaceholderStatus Inspect(string path)
    {
        string full = Path.GetFullPath(path);
        var fi = new FileInfo(full);
        long logicalSize = fi.Exists ? fi.Length : 0;

        uint high = 0;
        uint low = Kernel32Native.GetCompressedFileSizeW(full, out high);
        long compressedSize = low == Kernel32Native.INVALID_FILE_SIZE && System.Runtime.InteropServices.Marshal.GetLastPInvokeError() != 0
            ? -1
            : ((long)high << 32) | low;

        uint attrs = 0;
        uint reparseTag = 0;
        nint findHandle = Kernel32Native.FindFirstFileW(full, out WIN32_FIND_DATAW findData);
        if (findHandle != Kernel32Native.InvalidHandleValue)
        {
            attrs = findData.dwFileAttributes;
            if ((attrs & Kernel32Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            {
                reparseTag = findData.dwReserved0;
            }
            Kernel32Native.FindClose(findHandle);
        }

        CF_PLACEHOLDER_STATE tagState = CfNative.CfGetPlaceholderStateFromAttributeTag(attrs, reparseTag);
        CF_PLACEHOLDER_STANDARD_INFO stdInfo = default;
        bool hasStdInfo = false;

        nint handle = Kernel32Native.CreateFileW(
            full,
            Kernel32Native.FILE_READ_ATTRIBUTES,
            Kernel32Native.FILE_SHARE_READ | Kernel32Native.FILE_SHARE_WRITE | Kernel32Native.FILE_SHARE_DELETE,
            null,
            Kernel32Native.OPEN_EXISTING,
            Kernel32Native.FILE_FLAG_BACKUP_SEMANTICS | Kernel32Native.FILE_FLAG_OPEN_REPARSE_POINT,
            0);

        if (handle != Kernel32Native.InvalidHandleValue)
        {
            try
            {
                byte[] buf = new byte[4096];
                fixed (byte* bufPtr = buf)
                {
                    int hr = CfNative.CfGetPlaceholderInfo(
                        handle,
                        CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_STANDARD,
                        bufPtr,
                        (uint)buf.Length,
                        out uint returned);
                    if (hr >= 0 && returned >= (uint)sizeof(CF_PLACEHOLDER_STANDARD_INFO))
                    {
                        stdInfo = *(CF_PLACEHOLDER_STANDARD_INFO*)bufPtr;
                        hasStdInfo = true;
                    }
                }
            }
            finally
            {
                Kernel32Native.CloseHandle(handle);
            }
        }

        return new PlaceholderStatus(full, logicalSize, compressedSize, attrs, reparseTag, tagState, hasStdInfo, stdInfo);
    }

    public static List<CF_FILE_RANGE> QueryRanges(
        string path,
        CF_PLACEHOLDER_RANGE_INFO_CLASS infoClass = CF_PLACEHOLDER_RANGE_INFO_CLASS.CF_PLACEHOLDER_RANGE_INFO_ONDISK)
    {
        var result = new List<CF_FILE_RANGE>();
        string full = Path.GetFullPath(path);
        var fi = new FileInfo(full);
        if (!fi.Exists || fi.Length == 0)
        {
            return result;
        }

        nint handle = Kernel32Native.CreateFileW(
            full,
            Kernel32Native.FILE_READ_ATTRIBUTES,
            Kernel32Native.FILE_SHARE_READ | Kernel32Native.FILE_SHARE_WRITE | Kernel32Native.FILE_SHARE_DELETE,
            null,
            Kernel32Native.OPEN_EXISTING,
            Kernel32Native.FILE_FLAG_BACKUP_SEMANTICS | Kernel32Native.FILE_FLAG_OPEN_REPARSE_POINT,
            0);
        if (handle == Kernel32Native.InvalidHandleValue)
        {
            return result;
        }

        try
        {
            long fileLen = fi.Length;
            long cursor = 0;
            var buf = new CF_FILE_RANGE[256];
            while (cursor < fileLen)
            {
                fixed (CF_FILE_RANGE* ptr = buf)
                {
                    int hr = CfNative.CfGetPlaceholderRangeInfo(
                        handle,
                        infoClass,
                        cursor,
                        fileLen - cursor,
                        ptr,
                        (uint)(buf.Length * sizeof(CF_FILE_RANGE)),
                        out uint returned);
                    int count = (int)(returned / (uint)sizeof(CF_FILE_RANGE));
                    if (count <= 0)
                    {
                        break;
                    }
                    for (int i = 0; i < count; i++)
                    {
                        result.Add(buf[i]);
                    }
                    CF_FILE_RANGE last = buf[count - 1];
                    long nextCursor = last.StartingOffset + last.Length;
                    if (nextCursor <= cursor || hr >= 0 && count < buf.Length)
                    {
                        break;
                    }
                    cursor = nextCursor;
                }
            }
        }
        finally
        {
            Kernel32Native.CloseHandle(handle);
        }
        return result;
    }

    public static void PrintStatus(string path, bool includeRanges = false)
    {
        var s = Inspect(path);
        Console.WriteLine($"Path:          {s.Path}");
        Console.WriteLine($"Logical size:  {s.LogicalSize:N0} bytes");
        Console.WriteLine($"On-disk size:  {(s.OnDiskCompressedSize >= 0 ? $"{s.OnDiskCompressedSize:N0} bytes" : "unavailable")}");
        Console.WriteLine($"Attributes:    0x{s.Attributes:X8} ({FormatAttribFlags(s.Attributes)})");
        Console.WriteLine($"Reparse tag:   0x{s.ReparseTag:X8} (isCloud={Kernel32Native.IsCloudReparseTag(s.ReparseTag)})");
        Console.WriteLine($"State (tag):   {s.AttributeTagState}");
        if (s.HasStandardInfo)
        {
            Console.WriteLine($"OnDiskData:    {s.StandardInfo.OnDiskDataSize:N0} bytes");
            Console.WriteLine($"ValidatedData: {s.StandardInfo.ValidatedDataSize:N0} bytes");
            Console.WriteLine($"ModifiedData:  {s.StandardInfo.ModifiedDataSize:N0} bytes");
            Console.WriteLine($"PinState:      {s.StandardInfo.PinState}");
            Console.WriteLine($"InSyncState:   {s.StandardInfo.InSyncState}");
            Console.WriteLine($"FileId:        0x{s.StandardInfo.FileId:X16}");
        }
        else
        {
            Console.WriteLine("StandardInfo:  unavailable (not a cloud placeholder or access denied)");
        }

        if (includeRanges)
        {
            List<CF_FILE_RANGE> ranges = QueryRanges(path);
            long total = ranges.Sum(r => r.Length);
            Console.WriteLine($"OnDiskRanges:  {ranges.Count:N0} range(s), {total:N0} bytes total");
            foreach (CF_FILE_RANGE r in ranges.Take(20))
            {
                Console.WriteLine($"  [{r.StartingOffset:N0}..+{r.Length:N0}]");
            }
            if (ranges.Count > 20)
            {
                Console.WriteLine($"  ... and {ranges.Count - 20:N0} more range(s).");
            }
        }
    }

    private const int HrCloudFileInUse = unchecked((int)0x80070187);
    private const int HrSharingViolation = unchecked((int)0x80070020);

    public static int Dehydrate(string path)
    {
        string full = Path.GetFullPath(path);
        nint handle = Kernel32Native.CreateFileW(
            full,
            Kernel32Native.GENERIC_READ,
            Kernel32Native.FILE_SHARE_READ | Kernel32Native.FILE_SHARE_WRITE | Kernel32Native.FILE_SHARE_DELETE,
            null,
            Kernel32Native.OPEN_EXISTING,
            0,
            0);
        if (handle == Kernel32Native.InvalidHandleValue)
        {
            Console.Error.WriteLine($"CreateFileW failed for '{full}': win32={System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}");
            return 1;
        }

        try
        {
            int hr = 0;
            int delayMs = 25;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                hr = CfNative.CfDehydratePlaceholder(handle, 0, CfAbi.CfEof, CF_DEHYDRATE_FLAGS.CF_DEHYDRATE_FLAG_NONE, null);
                if (hr >= 0 || (hr != HrCloudFileInUse && hr != HrSharingViolation))
                {
                    break;
                }
                Thread.Sleep(delayMs);
                delayMs *= 2;
            }
            if (hr < 0)
            {
                Console.Error.WriteLine($"CfDehydratePlaceholder failed for '{full}': HRESULT=0x{unchecked((uint)hr):X8}");
                return 1;
            }
            Console.WriteLine($"Dehydrated '{full}'.");
            return 0;
        }
        finally
        {
            Kernel32Native.CloseHandle(handle);
        }
    }

    public static int SetPinState(string path, CF_PIN_STATE pinState, bool recurse = false)
    {
        string full = Path.GetFullPath(path);
        nint handle = Kernel32Native.CreateFileW(
            full,
            Kernel32Native.FILE_READ_ATTRIBUTES,
            Kernel32Native.FILE_SHARE_READ | Kernel32Native.FILE_SHARE_WRITE | Kernel32Native.FILE_SHARE_DELETE,
            null,
            Kernel32Native.OPEN_EXISTING,
            Kernel32Native.FILE_FLAG_BACKUP_SEMANTICS,
            0);
        if (handle == Kernel32Native.InvalidHandleValue)
        {
            Console.Error.WriteLine($"CreateFileW failed for '{full}': win32={System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}");
            return 1;
        }

        try
        {
            CF_SET_PIN_FLAGS flags = recurse
                ? CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_RECURSE
                : CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE;
            int hr = CfNative.CfSetPinState(handle, pinState, flags, null);
            if (hr < 0)
            {
                Console.Error.WriteLine($"CfSetPinState({pinState}) failed for '{full}': HRESULT=0x{unchecked((uint)hr):X8}");
                return 1;
            }
            Console.WriteLine($"Set pin state of '{full}' to {pinState}.");
            return 0;
        }
        finally
        {
            Kernel32Native.CloseHandle(handle);
        }
    }

    private static string FormatAttribFlags(uint attrs)
    {
        var flags = new List<string>(5);
        if ((attrs & Kernel32Native.FILE_ATTRIBUTE_PINNED) != 0) flags.Add("P:PINNED");
        if ((attrs & Kernel32Native.FILE_ATTRIBUTE_UNPINNED) != 0) flags.Add("U:UNPINNED");
        if ((attrs & Kernel32Native.FILE_ATTRIBUTE_OFFLINE) != 0) flags.Add("O:OFFLINE");
        if ((attrs & Kernel32Native.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS) != 0) flags.Add("M:RECALL_ON_DATA_ACCESS");
        if ((attrs & Kernel32Native.FILE_ATTRIBUTE_RECALL_ON_OPEN) != 0) flags.Add("RECALL_ON_OPEN");
        if ((attrs & Kernel32Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0) flags.Add("REPARSE_POINT");
        if ((attrs & Kernel32Native.FILE_ATTRIBUTE_SPARSE_FILE) != 0) flags.Add("SPARSE");
        return flags.Count == 0 ? "normal" : string.Join('|', flags);
    }
}
