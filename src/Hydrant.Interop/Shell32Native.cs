using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Hydrant.Interop;

[SupportedOSPlatform("windows")]
public static unsafe partial class Shell32Native
{
    public const int SHCNE_ATTRIBUTES = 0x00000800;
    public const int SHCNE_UPDATEDIR = 0x00001000;
    public const int SHCNE_DRIVEREMOVED = 0x00000080;
    public const int SHCNE_DRIVEADD = 0x00000100;

    public const uint SHCNF_PATHW = 0x0005;
    public const uint SHCNF_FLUSH = 0x1000;

    [LibraryImport("shell32.dll")]
    public static partial void SHChangeNotify(int wEventId, uint uFlags, void* dwItem1, void* dwItem2);
}
