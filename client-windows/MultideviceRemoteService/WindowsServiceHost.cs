using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using MultideviceRemote.Host;

namespace MultideviceRemoteService;

/// <summary>
/// Host Windows Service (LocalSystem) berbasis Win32 SCM dan pengelola proses Desktop Agent
/// di dalam sesi konsol/RDP yang aktif agar Lock Screen (Winlogon) &amp; UAC dapat dikendalikan.
/// </summary>
internal static class WindowsServiceHost
{
    private delegate void ServiceMainDelegate(uint argc, IntPtr argv);
    private delegate uint HandlerExDelegate(uint dwControl, uint dwEventType, IntPtr lpEventData, IntPtr lpContext);

    private static readonly ServiceMainDelegate ServiceMainCallback = ServiceMain;
    private static readonly HandlerExDelegate ControlHandlerCallback = ServiceControlHandler;

    private static IntPtr _serviceStatusHandle;
    private static SERVICE_STATUS _serviceStatus;
    private static readonly ManualResetEventSlim _stopEvent = new(false);
    private static readonly AutoResetEvent _wakeEvent = new(false);
    private static volatile bool _forceAgentRestart;

    public static int RunService()
    {
        var table = new SERVICE_TABLE_ENTRYW[]
        {
            new()
            {
                lpServiceName = DesktopAgentProtocol.ServiceName,
                lpServiceProc = Marshal.GetFunctionPointerForDelegate(ServiceMainCallback)
            },
            new()
            {
                lpServiceName = null,
                lpServiceProc = IntPtr.Zero
            }
        };

        if (!StartServiceCtrlDispatcherW(table))
        {
            return Marshal.GetLastWin32Error();
        }
        return 0;
    }

    private static void ServiceMain(uint argc, IntPtr argv)
    {
        _serviceStatusHandle = RegisterServiceCtrlHandlerExW(
            DesktopAgentProtocol.ServiceName,
            ControlHandlerCallback,
            IntPtr.Zero);

        if (_serviceStatusHandle == IntPtr.Zero) return;

        _serviceStatus = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = SERVICE_START_PENDING,
            dwControlsAccepted = 0,
            dwWin32ExitCode = 0,
            dwWaitHint = 5000
        };
        SetServiceStatus(_serviceStatusHandle, ref _serviceStatus);

        _serviceStatus.dwCurrentState = SERVICE_RUNNING;
        _serviceStatus.dwControlsAccepted = SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN | SERVICE_ACCEPT_SESSIONCHANGE;
        _serviceStatus.dwWaitHint = 0;
        SetServiceStatus(_serviceStatusHandle, ref _serviceStatus);

        try
        {
            RunSessionSupervisorLoop();
        }
        finally
        {
            _serviceStatus.dwCurrentState = SERVICE_STOPPED;
            _serviceStatus.dwControlsAccepted = 0;
            SetServiceStatus(_serviceStatusHandle, ref _serviceStatus);
        }
    }

    private static uint ServiceControlHandler(uint dwControl, uint dwEventType, IntPtr lpEventData, IntPtr lpContext)
    {
        switch (dwControl)
        {
            case SERVICE_CONTROL_STOP:
            case SERVICE_CONTROL_SHUTDOWN:
                _serviceStatus.dwCurrentState = SERVICE_STOP_PENDING;
                _serviceStatus.dwWaitHint = 4000;
                SetServiceStatus(_serviceStatusHandle, ref _serviceStatus);
                _stopEvent.Set();
                _wakeEvent.Set();
                return NO_ERROR;

            case SERVICE_CONTROL_SESSIONCHANGE:
                if (dwEventType == WTS_SESSION_LOGON)
                {
                    _forceAgentRestart = true;
                }
                _wakeEvent.Set();
                return NO_ERROR;

            case SERVICE_CONTROL_INTERROGATE:
                return NO_ERROR;

            default:
                return ERROR_CALL_NOT_IMPLEMENTED;
        }
    }

    private static void RunSessionSupervisorLoop()
    {
        Process? agentProcess = null;
        uint activeAgentSessionId = uint.MaxValue;

        try
        {
            while (!_stopEvent.IsSet)
            {
                uint desiredSessionId = ResolveTargetSessionId();

                if (desiredSessionId == uint.MaxValue)
                {
                    TerminateAgent(ref agentProcess, ref activeAgentSessionId);
                    WaitHandle.WaitAny(new[] { _stopEvent.WaitHandle, _wakeEvent }, 1000);
                    continue;
                }

                bool needsRestart = _forceAgentRestart ||
                                    agentProcess == null ||
                                    agentProcess.HasExited ||
                                    activeAgentSessionId != desiredSessionId;

                if (needsRestart)
                {
                    _forceAgentRestart = false;
                    TerminateAgent(ref agentProcess, ref activeAgentSessionId);
                    if (_stopEvent.IsSet) break;

                    agentProcess = LaunchDesktopAgentInSession(desiredSessionId);
                    activeAgentSessionId = agentProcess != null ? desiredSessionId : uint.MaxValue;

                    if (agentProcess == null)
                    {
                        WaitHandle.WaitAny(new[] { _stopEvent.WaitHandle, _wakeEvent }, 1500);
                        continue;
                    }
                }

                using var procWait = new ProcessWaitHandle(agentProcess!.Handle);
                int idx = WaitHandle.WaitAny(new WaitHandle[] { _stopEvent.WaitHandle, _wakeEvent, procWait }, 2000);
                if (idx == 0) break;
                if (idx == 2)
                {
                    // Agent exited unexpectedly; small backoff avoids rapid respawn spin.
                    _stopEvent.Wait(500);
                }
            }
        }
        finally
        {
            TerminateAgent(ref agentProcess, ref activeAgentSessionId);
        }
    }

    private static uint ResolveTargetSessionId()
    {
        uint consoleId = WTSGetActiveConsoleSessionId();
        if (consoleId != uint.MaxValue)
        {
            return consoleId;
        }
        return uint.MaxValue;
    }

    private static void TerminateAgent(ref Process? proc, ref uint sessionId)
    {
        sessionId = uint.MaxValue;
        if (proc == null) return;

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1500);
            }
        }
        catch
        {
            // Ignore shutdown races.
        }
        finally
        {
            proc.Dispose();
            proc = null;
        }
    }

    private static Process? LaunchDesktopAgentInSession(uint sessionId)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
        {
            exePath = HostServiceControl.ServiceExePath;
        }

        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ALL_ACCESS, out IntPtr hProcessToken))
        {
            return null;
        }

        IntPtr hDupToken = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;
        try
        {
            if (!DuplicateTokenEx(
                    hProcessToken,
                    MAXIMUM_ALLOWED,
                    IntPtr.Zero,
                    SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation,
                    TOKEN_TYPE.TokenPrimary,
                    out hDupToken))
            {
                return null;
            }

            uint sidCopy = sessionId;
            if (!SetTokenInformation(hDupToken, TOKEN_INFORMATION_CLASS.TokenSessionId, ref sidCopy, sizeof(uint)))
            {
                return null;
            }

            CreateEnvironmentBlock(out envBlock, hDupToken, false);

            var si = new STARTUPINFOW
            {
                cb = Marshal.SizeOf<STARTUPINFOW>(),
                lpDesktop = "winsta0\\default",
                dwFlags = STARTF_USESHOWWINDOW,
                wShowWindow = SW_HIDE
            };

            string cmdLine = $"\"{exePath}\" --desktop-agent --session {sessionId}";
            uint flags = CREATE_NO_WINDOW | (envBlock != IntPtr.Zero ? CREATE_UNICODE_ENVIRONMENT : 0u);

            if (!CreateProcessAsUserW(
                    hDupToken,
                    exePath,
                    cmdLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    flags,
                    envBlock,
                    AppContext.BaseDirectory,
                    ref si,
                    out var pi))
            {
                return null;
            }

            CloseHandle(pi.hThread);
            try
            {
                return Process.GetProcessById((int)pi.dwProcessId);
            }
            finally
            {
                CloseHandle(pi.hProcess);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
            if (hDupToken != IntPtr.Zero) CloseHandle(hDupToken);
            CloseHandle(hProcessToken);
        }
    }

    public static int InstallAndStartService()
    {
        string exePath = Environment.ProcessPath ?? HostServiceControl.ServiceExePath;
        string binPath = $"\"{exePath}\" --service";

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero) return Marshal.GetLastWin32Error();

        try
        {
            IntPtr svc = OpenServiceW(scm, DesktopAgentProtocol.ServiceName, SERVICE_ALL_ACCESS);
            if (svc == IntPtr.Zero)
            {
                svc = CreateServiceW(
                    scm,
                    DesktopAgentProtocol.ServiceName,
                    DesktopAgentProtocol.ServiceDisplayName,
                    SERVICE_ALL_ACCESS,
                    SERVICE_WIN32_OWN_PROCESS,
                    SERVICE_AUTO_START,
                    SERVICE_ERROR_NORMAL,
                    binPath,
                    null,
                    IntPtr.Zero,
                    null,
                    null, // LocalSystem
                    null);
                if (svc == IntPtr.Zero)
                {
                    return Marshal.GetLastWin32Error();
                }
            }
            else
            {
                ChangeServiceConfigW(
                    svc,
                    SERVICE_WIN32_OWN_PROCESS,
                    SERVICE_AUTO_START,
                    SERVICE_ERROR_NORMAL,
                    binPath,
                    null,
                    IntPtr.Zero,
                    null,
                    null,
                    null,
                    DesktopAgentProtocol.ServiceDisplayName);
            }

            try
            {
                ConfigureFailureActions();

                if (!QueryServiceStatus(svc, out var status) || status.dwCurrentState != SERVICE_RUNNING)
                {
                    if (!StartServiceW(svc, 0, null))
                    {
                        int startErr = Marshal.GetLastWin32Error();
                        if (startErr != ERROR_SERVICE_ALREADY_RUNNING)
                        {
                            return startErr;
                        }
                    }

                    for (int i = 0; i < 40; i++)
                    {
                        if (QueryServiceStatus(svc, out status) && status.dwCurrentState == SERVICE_RUNNING)
                        {
                            break;
                        }
                        Thread.Sleep(250);
                    }
                }
                return 0;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static int UninstallService()
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero) return Marshal.GetLastWin32Error();

        try
        {
            IntPtr svc = OpenServiceW(scm, DesktopAgentProtocol.ServiceName, SERVICE_ALL_ACCESS);
            if (svc == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return err == ERROR_SERVICE_DOES_NOT_EXIST ? 0 : err;
            }

            try
            {
                if (QueryServiceStatus(svc, out var status) && status.dwCurrentState != SERVICE_STOPPED)
                {
                    ControlService(svc, SERVICE_CONTROL_STOP, out _);
                    for (int i = 0; i < 30; i++)
                    {
                        if (QueryServiceStatus(svc, out status) && status.dwCurrentState == SERVICE_STOPPED)
                        {
                            break;
                        }
                        Thread.Sleep(200);
                    }
                }

                return DeleteService(svc) ? 0 : Marshal.GetLastWin32Error();
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private static void ConfigureFailureActions()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"failure {DesktopAgentProtocol.ServiceName} reset= 86400 actions= restart/2000/restart/2000/restart/5000",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit(3000);
        }
        catch
        {
            // Non-fatal: automatic failure actions are optional hardening.
        }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(IntPtr processHandle)
        {
            SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(processHandle, ownsHandle: false);
        }
    }

    // ── Win32 SCM / Process P/Invoke ──────────────────────────────────────────

    private const uint NO_ERROR = 0;
    private const uint ERROR_CALL_NOT_IMPLEMENTED = 120;
    private const uint ERROR_SERVICE_ALREADY_RUNNING = 1056;
    private const uint ERROR_SERVICE_DOES_NOT_EXIST = 1060;

    private const uint SC_MANAGER_ALL_ACCESS = 0xF003F;
    private const uint SERVICE_ALL_ACCESS = 0xF01FF;
    private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const uint SERVICE_AUTO_START = 0x00000002;
    private const uint SERVICE_ERROR_NORMAL = 0x00000001;

    private const uint SERVICE_STOPPED = 0x00000001;
    private const uint SERVICE_START_PENDING = 0x00000002;
    private const uint SERVICE_STOP_PENDING = 0x00000003;
    private const uint SERVICE_RUNNING = 0x00000004;

    private const uint SERVICE_ACCEPT_STOP = 0x00000001;
    private const uint SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
    private const uint SERVICE_ACCEPT_SESSIONCHANGE = 0x00000080;

    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_CONTROL_INTERROGATE = 0x00000004;
    private const uint SERVICE_CONTROL_SHUTDOWN = 0x00000005;
    private const uint SERVICE_CONTROL_SESSIONCHANGE = 0x0000000E;
    private const uint WTS_SESSION_LOGON = 0x5;

    private const uint TOKEN_ALL_ACCESS = 0xF01FF;
    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint STARTF_USESHOWWINDOW = 0x00000001;
    private const short SW_HIDE = 0;

    private enum SECURITY_IMPERSONATION_LEVEL
    {
        SecurityImpersonation = 2
    }

    private enum TOKEN_TYPE
    {
        TokenPrimary = 1
    }

    private enum TOKEN_INFORMATION_CLASS
    {
        TokenSessionId = 12
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_TABLE_ENTRYW
    {
        public string? lpServiceName;
        public IntPtr lpServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcherW(SERVICE_TABLE_ENTRYW[] lpServiceStartTable);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(string lpServiceName, HandlerExDelegate lpHandlerProc, IntPtr lpContext);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr hServiceStatus, ref SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateServiceW(
        IntPtr hSCManager,
        string lpServiceName,
        string lpDisplayName,
        uint dwDesiredAccess,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string lpBinaryPathName,
        string? lpLoadOrderGroup,
        IntPtr lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(
        IntPtr hService,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string? lpBinaryPathName,
        string? lpLoadOrderGroup,
        IntPtr lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword,
        string? lpDisplayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, string[]? lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(IntPtr hService);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken,
        uint dwDesiredAccess,
        IntPtr lpTokenAttributes,
        SECURITY_IMPERSONATION_LEVEL ImpersonationLevel,
        TOKEN_TYPE TokenType,
        out IntPtr phNewToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(
        IntPtr TokenHandle,
        TOKEN_INFORMATION_CLASS TokenInformationClass,
        ref uint TokenInformation,
        uint TokenInformationLength);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, [MarshalAs(UnmanagedType.Bool)] bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUserW(
        IntPtr hToken,
        string? lpApplicationName,
        string? lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);
}
