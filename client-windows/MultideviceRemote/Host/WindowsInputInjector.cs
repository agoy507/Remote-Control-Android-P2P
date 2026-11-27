using System.IO.Pipes;
using Microsoft.Extensions.Logging;
using MultideviceRemote.Model;

namespace MultideviceRemote.Host;

/// <summary>
/// Menyuntikkan input mouse dan keyboard ke Windows dengan antrean coalescing pada worker thread khusus:
///  1. MouseMove yang menumpuk digabung (coalesce) ke posisi terbaru agar kursor tidak lag di belakang gesture/klik.
///  2. Jika MultideviceRemoteService (LocalSystem) aktif, input diteruskan melalui Named Pipe berlatensi rendah
///     sehingga tetap merespon di Lock Screen (Winlogon), prompt UAC, dan jendela Administrator.
///  3. Jika mode portabel tanpa service terkena blokir UIPI (win32Err=5), peringatan log dibatasi agar tidak membanjiri disk.
/// </summary>
public sealed class WindowsInputInjector : IDisposable
{
    private const long PipeProbeIntervalMs = 1_500L;
    private const long BlockedWarnIntervalMs = 5_000L;

    private readonly ILogger<WindowsInputInjector> _logger;
    private readonly string _inputPipeName;
    private readonly bool _checkServiceStateBeforeConnect;
    private readonly Win32DesktopInput _localInput;

    private readonly object _queueLock = new();
    private readonly LinkedList<RemoteControlPacket> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _workerThread;

    private NamedPipeClientStream? _pipeClient;
    private long _lastPipeProbeTicks;
    private volatile bool _releaseHeldPending;
    private bool _disposed;

    private long _lastBlockedWarnTicks;
    private int _suppressedBlockedCount;

    public event Action<int>? OnInputBlockedByPrivilege;

    public static int InputStructSize => Win32DesktopInput.InputStructSize;

    public static bool TryResolveVirtualKey(string key, out ushort vk, out bool isExtended) =>
        Win32DesktopInput.TryResolveVirtualKey(key, out vk, out isExtended);

    public WindowsInputInjector(string? customInputPipeName = null)
    {
        _logger = App.LoggerFactory.CreateLogger<WindowsInputInjector>();
        if (string.IsNullOrWhiteSpace(customInputPipeName))
        {
            _inputPipeName = DesktopAgentProtocol.DefaultInputPipeName;
            _checkServiceStateBeforeConnect = true;
        }
        else
        {
            _inputPipeName = customInputPipeName;
            _checkServiceStateBeforeConnect = false;
        }

        _localInput = new Win32DesktopInput(syncToInputDesktop: false, onSendInputFailed: HandleLocalSendInputFailed);

        _workerThread = new Thread(RunWorkerLoop)
        {
            IsBackground = true,
            Name = "WindowsInputInjectorWorker"
        };
        _workerThread.Start();
    }

    public void Execute(RemoteControlPacket packet)
    {
        if (_disposed) return;

        lock (_queueLock)
        {
            // Gabungkan burst MouseMove yang masih menunggu menjadi posisi kursor terbaru
            if (packet is MouseMovePacket && _queue.Last?.Value is MouseMovePacket)
            {
                _queue.Last.Value = packet;
            }
            else
            {
                if (_queue.Count >= 128)
                {
                    _queue.RemoveFirst();
                }
                _queue.AddLast(packet);
            }
        }
        _signal.Set();
    }

    /// <summary>Lepaskan tombol mouse yang masih tertahan saat sesi terputus agar tidak menempel di Windows.</summary>
    public void ReleaseHeldButtons()
    {
        if (_disposed) return;

        lock (_queueLock)
        {
            _queue.Clear();
            _releaseHeldPending = true;
        }
        _signal.Set();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }
        _signal.Set();
        try { _workerThread.Join(1000); } catch { /* ignore */ }
        ClosePipe();
        _cts.Dispose();
        _signal.Dispose();
    }

    private void RunWorkerLoop()
    {
        var waitHandles = new WaitHandle[] { _signal, _cts.Token.WaitHandle };

        while (!_cts.IsCancellationRequested)
        {
            int signaled = WaitHandle.WaitAny(waitHandles);
            if (signaled == 1 || _cts.IsCancellationRequested) break;

            while (!_cts.IsCancellationRequested)
            {
                if (_releaseHeldPending)
                {
                    _releaseHeldPending = false;
                    DispatchReleaseHeld();
                }

                RemoteControlPacket? next = null;
                lock (_queueLock)
                {
                    if (_queue.Count > 0)
                    {
                        next = _queue.First!.Value;
                        _queue.RemoveFirst();
                    }
                }

                if (next == null) break;
                DispatchPacket(next);
            }
        }

        DispatchReleaseHeld();
        ClosePipe();
    }

    private void DispatchPacket(RemoteControlPacket packet)
    {
        try
        {
            // LockWorkStation harus dijalankan dari proses di sesi user aktif, bukan service Session 0
            bool forceLocal = packet is SystemKeyPacket sys &&
                              string.Equals(sys.Action, "LOCK_SCREEN", StringComparison.OrdinalIgnoreCase);

            if (!forceLocal && TrySendViaServicePipe(DesktopAgentProtocol.InputKindPacket, ControlPacketCodec.Encode(packet)))
            {
                return;
            }

            _localInput.Dispatch(packet, _cts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal menyuntikkan input Windows");
        }
    }

    private void DispatchReleaseHeld()
    {
        try
        {
            TrySendViaServicePipe(DesktopAgentProtocol.InputKindReleaseHeld, ReadOnlySpan<byte>.Empty);
        }
        catch { /* ignore */ }

        try
        {
            _localInput.ReleaseHeldButtons();
        }
        catch { /* ignore */ }
    }

    private bool TrySendViaServicePipe(byte kind, ReadOnlySpan<byte> payload)
    {
        var pipe = EnsurePipeConnected();
        if (pipe == null) return false;

        try
        {
            DesktopAgentProtocol.WriteInputMessage(pipe, kind, payload);
            return true;
        }
        catch
        {
            ClosePipe();
            return false;
        }
    }

    private NamedPipeClientStream? EnsurePipeConnected()
    {
        if (_pipeClient != null && _pipeClient.IsConnected)
        {
            return _pipeClient;
        }

        ClosePipe();

        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref _lastPipeProbeTicks);
        if (now - prev < PipeProbeIntervalMs)
        {
            return null;
        }
        Interlocked.Exchange(ref _lastPipeProbeTicks, now);

        if (_checkServiceStateBeforeConnect && HostServiceControl.GetServiceState() != HostServiceState.Running)
        {
            return null;
        }

        _pipeClient = DesktopAgentProtocol.TryConnectPipe(_inputPipeName, timeoutMs: 60);
        return _pipeClient;
    }

    private void ClosePipe()
    {
        try { _pipeClient?.Dispose(); } catch { /* ignore */ }
        _pipeClient = null;
    }

    private void HandleLocalSendInputFailed(int totalInputs, int win32Err)
    {
        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref _lastBlockedWarnTicks);
        if (now - prev >= BlockedWarnIntervalMs &&
            Interlocked.CompareExchange(ref _lastBlockedWarnTicks, now, prev) == prev)
        {
            int suppressed = Interlocked.Exchange(ref _suppressedBlockedCount, 0);
            if (suppressed > 0)
            {
                _logger.LogWarning(
                    "Win32 SendInput gagal (injected=0/{Total}, win32Err={Err}, +{Suppressed} terlewat). Desktop mungkin sedang Lock Screen / UAC / jendela Admin (UIPI).",
                    totalInputs, win32Err, suppressed);
            }
            else
            {
                _logger.LogWarning(
                    "Win32 SendInput gagal (injected=0/{Total}, win32Err={Err}). Desktop mungkin sedang Lock Screen / UAC / jendela Admin (UIPI).",
                    totalInputs, win32Err);
            }

            if (win32Err == 5)
            {
                OnInputBlockedByPrivilege?.Invoke(win32Err);
            }
        }
        else
        {
            Interlocked.Increment(ref _suppressedBlockedCount);
        }
    }
}
