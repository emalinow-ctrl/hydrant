using Hydrant.Core;
using Hydrant.Interop;

namespace Hydrant.Cli;

/// <summary>Reports whether the hydrantflt.sys minifilter service is running.</summary>
internal static unsafe class AlignmentFilterProbe
{
    public static bool IsRunning() => IsServiceRunning(HydrationPolicyChoice.AlignmentFilterServiceName);

    /// <summary>Whether a Windows service or driver is running. False when it isn't installed or can't be queried.</summary>
    public static bool IsServiceRunning(string serviceName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        nint scm = Advapi32Native.OpenSCManagerW(null, null, Advapi32Native.SC_MANAGER_CONNECT);
        if (scm == 0)
        {
            return false;
        }

        try
        {
            nint svc = Advapi32Native.OpenServiceW(scm, serviceName, Advapi32Native.SERVICE_QUERY_STATUS);
            if (svc == 0)
            {
                return false;
            }

            try
            {
                Advapi32Native.SERVICE_STATUS status;
                return Advapi32Native.QueryServiceStatus(svc, &status) &&
                       status.dwCurrentState == Advapi32Native.SERVICE_RUNNING;
            }
            finally
            {
                Advapi32Native.CloseServiceHandle(svc);
            }
        }
        finally
        {
            Advapi32Native.CloseServiceHandle(scm);
        }
    }
}
