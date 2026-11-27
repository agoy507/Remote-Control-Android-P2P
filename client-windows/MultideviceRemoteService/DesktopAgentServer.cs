using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using MultideviceRemote.Host;
using MultideviceRemote.Model;

namespace MultideviceRemoteService;

/// <summary>
/// Server Named Pipe untuk Desktop Agent berhak SYSTEM di dalam sesi konsol/RDP aktif.
/// Menyediakan dua pipe terpisah (InputPipe latensi rendah dan CapturePipe video I420)
/// agar event mouse/keyboard tidak pernah tertahan oleh frame video, dan menyinkronkan
/// thread khusus Win32 ke desktop aktif (Default <-> Winlogon Lock Screen / UAC).
/// </summary>
public sealed class DesktopAgentServer : IDisposable
{
    private readonly uint _targetSessionId;
    private readonly string _inputPipeName;
    private readonly string _capturePipeName;
    private readonly bool _enforceClientProcessCheck;
    private readonly CancellationTokenSource _cts = new();

    private Thread? _inputServerThread;
    private Thread? _inputWorkerThread;
    private Thread? _captureServerThread;

    private readonly object _inputQueueLock = new();
    private readonly LinkedList<RemoteControlPacket> _inputQueue = new();
    private readonly AutoResetEvent _inputSignal = new(false);
    private volatile bool _releaseHeldPending;

    public DesktopAgentServer(
        uint targetSessionId,
        string inputPipeName = DesktopAgentProtocol.DefaultInputPipeName,
        string capturePipeName = DesktopAgentProtocol.DefaultCapturePipeName,
        bool enforceClientProcessCheck = true)
    {
        _targetSessionId = targetSessionId;
        _inputPipeName = inputPipeName;
        _capturePipeName = capturePipeName;
        _enforceClientProcessCheck = enforceClientProcessCheck;
    }

    public void Start()
    {
        _inputWorkerThread = new Thread(RunInputWorkerLoop)
        {
            IsBackground = true,
            Name = "DesktopAgentInputWorker"
        };
        _inputWorkerThread.Start();

        _inputServerThread = new Thread(RunInputPipeServerLoop)
        {
            IsBackground = true,
            Name = "DesktopAgentInputPipe"
        };
        _inputServerThread.Start();

        _captureServerThread = new Thread(RunCapturePipeServerLoop)
        {
            IsBackground = true,
            Name = "DesktopAgentCapturePipe"
        };
        _captureServerThread.Start();
    }

    public void Stop()
    {
        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }
        _inputSignal.Set();
    }

    public void Dispose()
    {
        Stop();
        _cts.Dispose();
        _inputSignal.Dispose();
    }

    private void RunInputWorkerLoop()
    {
        var inputExecutor = new Win32DesktopInput(syncToInputDesktop: true);
        var handles = new WaitHandle[] { _inputSignal, _cts.Token.WaitHandle };

        while (!_cts.IsCancellationRequested)
        {
            int signaled = WaitHandle.WaitAny(handles);
            if (signaled == 1 || _cts.IsCancellationRequested) break;

            while (!_cts.IsCancellationRequested)
            {
                if (_releaseHeldPending)
                {
                    _releaseHeldPending = false;
                    inputExecutor.ReleaseHeldButtons();
                }

                RemoteControlPacket? next = null;
                lock (_inputQueueLock)
                {
                    if (_inputQueue.Count > 0)
                    {
                        next = _inputQueue.First!.Value;
                        _inputQueue.RemoveFirst();
                    }
                }

                if (next == null) break;
                try
                {
                    inputExecutor.Dispatch(next, _cts.Token);
                }
                catch
                {
                    // Never allow transient input errors to crash the service agent worker.
                }
            }
        }

        try { inputExecutor.ReleaseHeldButtons(); } catch { /* ignore */ }
    }

    private void EnqueueInputPacket(RemoteControlPacket packet)
    {
        lock (_inputQueueLock)
        {
            if (packet is MouseMovePacket && _inputQueue.Last?.Value is MouseMovePacket)
            {
                _inputQueue.Last.Value = packet;
            }
            else
            {
                if (_inputQueue.Count >= 128)
                {
                    _inputQueue.RemoveFirst();
                }
                _inputQueue.AddLast(packet);
            }
        }
        _inputSignal.Set();
    }

    private void RunInputPipeServerLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreateSecuredPipe(_inputPipeName, 64 * 1024, 64 * 1024);
                WaitForConnectionWithCancellation(pipe, _cts.Token);
                if (_cts.IsCancellationRequested) break;

                if (!VerifyConnectedClient(pipe))
                {
                    continue;
                }

                while (!_cts.IsCancellationRequested && pipe.IsConnected)
                {
                    if (!DesktopAgentProtocol.TryReadInputMessage(pipe, out byte kind, out byte[] payload))
                    {
                        break;
                    }

                    if (kind == DesktopAgentProtocol.InputKindReleaseHeld)
                    {
                        lock (_inputQueueLock)
                        {
                            _inputQueue.Clear();
                            _releaseHeldPending = true;
                        }
                        _inputSignal.Set();
                    }
                    else if (kind == DesktopAgentProtocol.InputKindPacket && payload.Length > 0)
                    {
                        var packet = ControlPacketCodec.Decode(payload);
                        if (packet != null)
                        {
                            EnqueueInputPacket(packet);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                Thread.Sleep(200);
            }
            finally
            {
                lock (_inputQueueLock)
                {
                    _inputQueue.Clear();
                    _releaseHeldPending = true;
                }
                _inputSignal.Set();
                try { pipe?.Dispose(); } catch { /* ignore */ }
            }
        }
    }

    private void RunCapturePipeServerLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreateSecuredPipe(_capturePipeName, 4 * 1024 * 1024, 64 * 1024);
                WaitForConnectionWithCancellation(pipe, _cts.Token);
                if (_cts.IsCancellationRequested) break;

                if (!VerifyConnectedClient(pipe))
                {
                    continue;
                }

                ServeCaptureClient(pipe);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                Thread.Sleep(200);
            }
            finally
            {
                try { pipe?.Dispose(); } catch { /* ignore */ }
            }
        }
    }

    private void ServeCaptureClient(NamedPipeServerStream pipe)
    {
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        using var capture = new Win32DesktopCapture();
        object writeLock = new();
        int maxLongEdge = 1920;
        int fps = 24;
        bool streaming = false;
        bool pullMode = false;
        bool includeCursor = true;
        using var captureTrigger = new AutoResetEvent(false);

        var cmdReader = new Thread(() =>
        {
            try
            {
                while (!sessionCts.IsCancellationRequested && pipe.IsConnected)
                {
                    if (!DesktopAgentProtocol.TryReadCaptureCommand(pipe, out byte cmd, out int edge, out int nextFps))
                    {
                        break;
                    }

                    if (cmd == DesktopAgentProtocol.CaptureCmdRequestFrame ||
                        cmd == DesktopAgentProtocol.CaptureCmdRequestFrameNoCursor)
                    {
                        Volatile.Write(ref maxLongEdge, Math.Clamp(edge, 640, 3840));
                        Volatile.Write(ref fps, Math.Clamp(nextFps, 1, 60));
                        Volatile.Write(ref includeCursor, cmd == DesktopAgentProtocol.CaptureCmdRequestFrame);
                        Volatile.Write(ref pullMode, true);
                        Volatile.Write(ref streaming, true);
                        captureTrigger.Set();
                    }
                    else if (cmd == DesktopAgentProtocol.CaptureCmdConfig)
                    {
                        Volatile.Write(ref maxLongEdge, Math.Clamp(edge, 640, 3840));
                        Volatile.Write(ref fps, Math.Clamp(nextFps, 1, 60));
                        Volatile.Write(ref pullMode, false);
                        Volatile.Write(ref streaming, true);
                        captureTrigger.Set();
                    }
                    else if (cmd == DesktopAgentProtocol.CaptureCmdStop)
                    {
                        Volatile.Write(ref streaming, false);
                    }
                }
            }
            catch
            {
                // Pipe closed or disconnected.
            }
            finally
            {
                sessionCts.Cancel();
            }
        })
        {
            IsBackground = true,
            Name = "DesktopAgentCaptureCmdReader"
        };
        cmdReader.Start();

        IntPtr assignedDesk = IntPtr.Zero;
        string currentDeskName = string.Empty;
        bool wasBlocked = false;
        long lastBlockedNotifyTicks = 0;

        try
        {
            var waitHandles = new[] { captureTrigger, sessionCts.Token.WaitHandle };
            while (!sessionCts.IsCancellationRequested && pipe.IsConnected)
            {
                bool isPull = Volatile.Read(ref pullMode);
                if (!Volatile.Read(ref streaming) || isPull)
                {
                    if (WaitHandle.WaitAny(waitHandles) == 1 || sessionCts.IsCancellationRequested)
                    {
                        break;
                    }
                    if (!Volatile.Read(ref streaming))
                    {
                        continue;
                    }
                    isPull = Volatile.Read(ref pullMode);
                }

                long frameStartTicks = Stopwatch.GetTimestamp();
                NativeDesktopMethods.SyncThreadToInputDesktop(
                    ref assignedDesk,
                    ref currentDeskName,
                    out bool desktopSwitched,
                    out int deskErr);

                if (desktopSwitched)
                {
                    capture.ReleaseSurfaces();
                }

                int edgeSnap = Volatile.Read(ref maxLongEdge);
                int fpsSnap = Math.Max(1, Volatile.Read(ref fps));
                bool cursorSnap = Volatile.Read(ref includeCursor);

                var frame = capture.CaptureI420Frame(
                    edgeSnap,
                    includeCursor: cursorSnap,
                    allowSkipIfUnchanged: isPull,
                    forceCapture: desktopSwitched || wasBlocked);
                if (frame.Success && frame.Unchanged)
                {
                    wasBlocked = false;
                    lock (writeLock)
                    {
                        DesktopAgentProtocol.WriteCaptureFrame(
                            pipe,
                            DesktopAgentProtocol.CaptureMsgFrameUnchanged,
                            0,
                            frame.Width,
                            frame.Height,
                            0,
                            ReadOnlySpan<byte>.Empty);
                    }
                }
                else if (frame.Success && frame.I420Data != null)
                {
                    byte flags = (desktopSwitched || wasBlocked)
                        ? DesktopAgentProtocol.FrameFlagDesktopSwitched
                        : (byte)0;
                    wasBlocked = false;

                    lock (writeLock)
                    {
                        DesktopAgentProtocol.WriteCaptureFrame(
                            pipe,
                            DesktopAgentProtocol.CaptureMsgFrameI420,
                            flags,
                            frame.Width,
                            frame.Height,
                            0,
                            frame.I420Data.AsSpan(0, frame.I420Length));
                    }

                    if (!isPull)
                    {
                        double targetMs = 1000.0 / fpsSnap;
                        double elapsedMs = (Stopwatch.GetTimestamp() - frameStartTicks) * 1000.0 / Stopwatch.Frequency;
                        int sleepMs = (int)Math.Floor(targetMs - elapsedMs);
                        if (sleepMs > 0)
                        {
                            sessionCts.Token.WaitHandle.WaitOne(sleepMs);
                        }
                    }
                }
                else
                {
                    int errCode = frame.Win32Error != 0 ? frame.Win32Error : deskErr;
                    long now = Environment.TickCount64;
                    bool shouldSendBlocked = isPull || !wasBlocked || (now - lastBlockedNotifyTicks >= 1000L);
                    if (shouldSendBlocked)
                    {
                        lastBlockedNotifyTicks = now;
                        lock (writeLock)
                        {
                            DesktopAgentProtocol.WriteCaptureFrame(
                                pipe,
                                DesktopAgentProtocol.CaptureMsgBlocked,
                                0,
                                0,
                                0,
                                errCode,
                                ReadOnlySpan<byte>.Empty);
                        }
                    }
                    wasBlocked = true;
                    capture.ReleaseSurfaces();
                    if (!isPull)
                    {
                        sessionCts.Token.WaitHandle.WaitOne(180);
                    }
                }
            }
        }
        catch
        {
            // Pipe write failed on disconnect; clean exit returns server loop to WaitForConnection.
        }
        finally
        {
            sessionCts.Cancel();
        }
    }

    private NamedPipeServerStream CreateSecuredPipe(string pipeName, int outBufferBytes, int inBufferBytes)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        if (_enforceClientProcessCheck)
        {
            var userSid = TryGetSessionUserSid(_targetSessionId);
            if (userSid != null)
            {
                security.AddAccessRule(new PipeAccessRule(
                    userSid,
                    PipeAccessRights.ReadWrite,
                    AccessControlType.Allow));
            }
            else
            {
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
                    PipeAccessRights.ReadWrite,
                    AccessControlType.Allow));
            }
        }
        else
        {
            using var id = WindowsIdentity.GetCurrent();
            if (id.User != null)
            {
                security.AddAccessRule(new PipeAccessRule(
                    id.User,
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
            }
        }

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferBytes,
            outBufferBytes,
            security);
    }

    private bool VerifyConnectedClient(NamedPipeServerStream pipe)
    {
        if (!_enforceClientProcessCheck) return true;

        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint clientPid) || clientPid == 0)
        {
            return false;
        }

        if (!ProcessIdToSessionId(clientPid, out uint clientSessionId) || clientSessionId != _targetSessionId)
        {
            return false;
        }

        string expectedUiExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "MultideviceRemote.exe"));
        string? actualExe = TryGetProcessImagePath(clientPid);
        return !string.IsNullOrEmpty(actualExe) &&
               string.Equals(Path.GetFullPath(actualExe), expectedUiExe, StringComparison.OrdinalIgnoreCase);
    }

    private static void WaitForConnectionWithCancellation(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var task = pipe.WaitForConnectionAsync(ct);
        task.GetAwaiter().GetResult();
    }

    private static SecurityIdentifier? TryGetSessionUserSid(uint sessionId)
    {
        if (!WTSQueryUserToken(sessionId, out IntPtr userToken) || userToken == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            using var identity = new WindowsIdentity(userToken);
            return identity.User;
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(userToken);
        }
    }

    private static string? TryGetProcessImagePath(uint pid)
    {
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return null;

        try
        {
            var sb = new StringBuilder(512);
            int size = sb.Capacity;
            return QueryFullProcessImageNameW(hProc, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);
}
