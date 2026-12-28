using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Hydrant.Interop;

namespace Hydrant.Cli;

/// <summary>
/// NativeAOT Win32 Service Control Manager (SCM) host for <c>hydrant service</c>.
/// Calls <c>StartServiceCtrlDispatcherW</c>, <c>RegisterServiceCtrlHandlerExW</c>,
/// and <c>SetServiceStatus</c> directly via <see cref="Advapi32Native"/> and propagates
/// <c>SERVICE_CONTROL_STOP</c> / <c>SERVICE_CONTROL_SHUTDOWN</c> cleanly into <see cref="MultiMountHost"/>.
/// </summary>
[SupportedOSPlatform("windows10.0.16299")]
internal static unsafe class ServiceHost
{
    public const string ServiceName = "HydrantService";

    private static nint _statusHandle;
    private static CancellationTokenSource? _stopCts;
    private static string[] _serviceArgs = [];

    public static int Run(string[] args)
    {
        _serviceArgs = args;
        _stopCts = new CancellationTokenSource();

        fixed (char* namePtr = ServiceName)
        {
            var table = stackalloc Advapi32Native.SERVICE_TABLE_ENTRYW[2];
            table[0] = new Advapi32Native.SERVICE_TABLE_ENTRYW
            {
                ServiceName = namePtr,
                ServiceProc = &ServiceMain,
            };
            table[1] = default;

            if (!Advapi32Native.StartServiceCtrlDispatcherW(table))
            {
                int err = Marshal.GetLastPInvokeError();
                Console.Error.WriteLine($"StartServiceCtrlDispatcherW failed (win32={err}). Run under Windows SCM (sc.exe create {ServiceName} binPath= \"... hydrant.exe service [--config mounts.json | mount ...]\").");
                _stopCts.Dispose();
                return err == 0 ? 1 : err;
            }
        }
        _stopCts.Dispose();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void ServiceMain(uint argc, char** argv)
    {
        _statusHandle = Advapi32Native.RegisterServiceCtrlHandlerExW(ServiceName, &ControlHandler, null);
        if (_statusHandle == 0 || _stopCts is null)
        {
            return;
        }

        ReportState(Advapi32Native.SERVICE_START_PENDING, 0, waitHintMs: 5000);
        try
        {
            int code = Program.RunDaemonOrSingleMountUnderService(_serviceArgs, _stopCts.Token, onReady: () =>
            {
                ReportState(
                    Advapi32Native.SERVICE_RUNNING,
                    Advapi32Native.SERVICE_ACCEPT_STOP | Advapi32Native.SERVICE_ACCEPT_SHUTDOWN);
            });
            ReportState(Advapi32Native.SERVICE_STOPPED, 0, exitCode: (uint)code);
        }
        catch
        {
            ReportState(Advapi32Native.SERVICE_STOPPED, 0, exitCode: 1);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ControlHandler(uint control, uint eventType, void* eventData, void* context)
    {
        if (control is Advapi32Native.SERVICE_CONTROL_STOP or Advapi32Native.SERVICE_CONTROL_SHUTDOWN)
        {
            ReportState(Advapi32Native.SERVICE_STOP_PENDING, 0, waitHintMs: 5000);
            try
            {
                _stopCts?.Cancel();
            }
            catch
            {
            }
        }
        return 0;
    }

    private static void ReportState(uint state, uint accepted, uint exitCode = 0, uint waitHintMs = 0)
    {
        if (_statusHandle == 0)
        {
            return;
        }
        var status = new Advapi32Native.SERVICE_STATUS
        {
            dwServiceType = Advapi32Native.SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = state,
            dwControlsAccepted = accepted,
            dwWin32ExitCode = exitCode,
            dwServiceSpecificExitCode = 0,
            dwCheckPoint = 0,
            dwWaitHint = waitHintMs,
        };
        Advapi32Native.SetServiceStatus(_statusHandle, &status);
    }
}
