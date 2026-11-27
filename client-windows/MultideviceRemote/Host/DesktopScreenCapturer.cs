using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;
using SIPSorceryMedia.Encoders.Codecs;
using vpxmd;

namespace MultideviceRemote.Host;

/// <summary>
/// Menangkap layar desktop Windows (termasuk Lock Screen Winlogon &amp; UAC bila MultideviceRemoteService aktif,
/// atau fallback Win32 GDI lokal bila mode portabel) dan meng-encode ke frame VP8 real-time rendah latensi
/// (VpxCodecEncConfigSet + VP8E_SET_CPUUSED + pull pipe tanpa antrean) serta pemulihan keyframe instan.
/// </summary>
public sealed class DesktopScreenCapturer : IDisposable
{
    private const long ServiceProbeIntervalMs = 1_500L;

    private static readonly FieldInfo? Vp8EncoderField =
        typeof(VpxVideoEncoder).GetField("_vp8Encoder", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly FieldInfo? VpxEncodeCtxField =
        typeof(Vp8Codec).GetField("_vpxEncodeCtx", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly PropertyInfo? VpxCtxInstanceProp =
        typeof(VpxCodecCtx).GetProperty("__Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

    [DllImport("vpxmd.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vpx_codec_control_")]
    private static extern int VpxCodecControlInt(IntPtr ctx, int ctrlId, int value);

    [DllImport("vpxmd.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vpx_codec_control_")]
    private static extern int VpxCodecControlUInt(IntPtr ctx, int ctrlId, uint value);

    private readonly ILogger<DesktopScreenCapturer> _logger;
    private readonly string _capturePipeName;
    private readonly bool _checkServiceStateBeforeConnect;
    private readonly object _encoderLock = new();
    private readonly object _stateLock = new();

    private VpxVideoEncoder _encoder;
    private CancellationTokenSource? _cts;
    private Thread? _captureThread;
    private bool _disposed;

    private string _qualityPreset;
    private int _maxLongEdge;
    private int _fps;
    private uint _targetKbps;
    private uint _minQuantizer;
    private uint _maxQuantizer;
    private volatile bool _forceNextKeyFrame = true;
    private volatile bool _hideCursorInVideo;
    private volatile bool _forceCursorShapeResend;
    private int _configVersion = 1;

    private int _lastWidth;
    private int _lastHeight;

    public event Action<uint, byte[]>? OnEncodedVideoFrame;
    public event Action<string>? OnCaptureDiagnostic;
    public event Action<bool, int, int, int, int, byte[]>? OnCursorShapeChanged;

    public DesktopScreenCapturer(string qualityPreset = "SHARP_HD", string? customCapturePipeName = null)
    {
        _logger = App.LoggerFactory.CreateLogger<DesktopScreenCapturer>();
        _qualityPreset = string.IsNullOrWhiteSpace(qualityPreset) ? "SHARP_HD" : qualityPreset;
        if (string.IsNullOrWhiteSpace(customCapturePipeName))
        {
            _capturePipeName = DesktopAgentProtocol.DefaultCapturePipeName;
            _checkServiceStateBeforeConnect = true;
        }
        else
        {
            _capturePipeName = customCapturePipeName;
            _checkServiceStateBeforeConnect = false;
        }

        ApplyPresetValues(_qualityPreset, out _maxLongEdge, out _fps, out _targetKbps, out _minQuantizer, out _maxQuantizer);
        _encoder = new VpxVideoEncoder { TargetKbps = _targetKbps };
    }

    public static void ConvertBgraToI420(byte[] bgra, int width, int height, byte[] i420) =>
        Win32DesktopCapture.ConvertBgraToI420(bgra, width, height, i420);

    public List<VideoFormat> GetVideoSourceFormats()
    {
        lock (_encoderLock)
        {
            return new List<VideoFormat>(_encoder.SupportedFormats);
        }
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (_disposed || _cts != null) return;
            _cts = new CancellationTokenSource();
            _forceNextKeyFrame = true;
            var token = _cts.Token;
            _captureThread = new Thread(() => CaptureLoop(token))
            {
                IsBackground = true,
                Name = "DesktopScreenCapturer"
            };
            _captureThread.Start();
            _logger.LogInformation("DesktopScreenCapturer dimulai ({Preset}, maxEdge={Edge}, fps={Fps}, kbps={Kbps})",
                _qualityPreset, _maxLongEdge, _fps, _targetKbps);
        }
    }

    public void Stop()
    {
        Thread? threadToWait;
        CancellationTokenSource? ctsToCancel;
        lock (_stateLock)
        {
            ctsToCancel = _cts;
            threadToWait = _captureThread;
            _cts = null;
            _captureThread = null;
        }

        if (ctsToCancel != null)
        {
            try { ctsToCancel.Cancel(); } catch { /* ignore */ }
            if (threadToWait != null && threadToWait.IsAlive && !ReferenceEquals(Thread.CurrentThread, threadToWait))
            {
                try { threadToWait.Join(TimeSpan.FromSeconds(2)); } catch { /* ignore */ }
            }
            ctsToCancel.Dispose();
        }
    }

    public void UpdateQualityPreset(string preset)
    {
        ApplyPresetValues(preset, out int edge, out int fps, out uint kbps, out uint minQ, out uint maxQ);
        lock (_encoderLock)
        {
            if (_disposed) return;
            _qualityPreset = preset;
            _maxLongEdge = edge;
            _fps = fps;
            if (_targetKbps != kbps || _minQuantizer != minQ || _maxQuantizer != maxQ)
            {
                _targetKbps = kbps;
                _minQuantizer = minQ;
                _maxQuantizer = maxQ;
                RecreateEncoderLocked();
                if (_lastWidth > 0 && _lastHeight > 0)
                {
                    ConfigureVp8EncoderLocked(_lastWidth, _lastHeight);
                }
            }
            _forceNextKeyFrame = true;
            Interlocked.Increment(ref _configVersion);
        }
        _logger.LogInformation("Kualitas host diubah ke {Preset} (maxEdge={Edge}, fps={Fps}, kbps={Kbps}, Q={MinQ}..{MaxQ})",
            preset, edge, fps, kbps, minQ, maxQ);
    }

    public void ForceKeyFrame()
    {
        _forceNextKeyFrame = true;
        lock (_encoderLock)
        {
            if (!_disposed)
            {
                _encoder.ForceKeyFrame();
            }
        }
    }

    public void SetCursorHiddenInVideo(bool hide)
    {
        if (_hideCursorInVideo == hide) return;
        _hideCursorInVideo = hide;
        _forceNextKeyFrame = true;
    }

    public void RequestCursorShapeResend()
    {
        _forceCursorShapeResend = true;
    }

    private void RecreateEncoderLocked()
    {
        _encoder.Dispose();
        _encoder = new VpxVideoEncoder { TargetKbps = _targetKbps };
        _encoder.ForceKeyFrame();
    }

    private void ConfigureVp8EncoderLocked(int width, int height)
    {
        if (width <= 0 || height <= 0 || Vp8EncoderField == null || VpxEncodeCtxField == null)
            return;

        try
        {
            var vp8 = Vp8EncoderField.GetValue(_encoder) as Vp8Codec;
            if (vp8 == null)
            {
                vp8 = new Vp8Codec();
                vp8.InitialiseEncoder((uint)width, (uint)height, _targetKbps);
                Vp8EncoderField.SetValue(_encoder, vp8);
            }

            if (VpxEncodeCtxField.GetValue(vp8) is VpxCodecCtx ctx && ctx.config.Enc is VpxCodecEncCfg cfg)
            {
                cfg.RcTargetBitrate = _targetKbps;
                cfg.RcMinQuantizer = _minQuantizer;
                cfg.RcMaxQuantizer = _maxQuantizer;
                cfg.GThreads = (uint)Math.Clamp(Environment.ProcessorCount, 2, 8);
                cfg.GLagInFrames = 0;
                cfg.GErrorResilient = 1;
                cfg.RcEndUsage = VpxRcMode.VPX_CBR;
                cfg.RcUndershootPct = 100;
                cfg.RcOvershootPct = 15;
                cfg.RcBufSz = 120;
                cfg.RcBufInitialSz = 60;
                cfg.RcBufOptimalSz = 80;
                cfg.RcDropframeThresh = 0;
                cfg.RcResizeAllowed = 0;

                var err = vpx_encoder.VpxCodecEncConfigSet(ctx, cfg);

                if (VpxCtxInstanceProp?.GetValue(ctx) is IntPtr ctxPtr && ctxPtr != IntPtr.Zero)
                {
                    VpxCodecControlInt(ctxPtr, (int)Vp8eEncControlId.VP8E_SET_CPUUSED, 12);
                    VpxCodecControlInt(ctxPtr, (int)Vp8eEncControlId.VP8E_SET_TOKEN_PARTITIONS, (int)Vp8eTokenPartitions.VP8FOUR_TOKENPARTITION);
                    VpxCodecControlUInt(ctxPtr, (int)Vp8eEncControlId.VP8E_SET_SCREEN_CONTENT_MODE, 1u);
                    VpxCodecControlUInt(ctxPtr, (int)Vp8eEncControlId.VP8E_SET_STATIC_THRESHOLD, 100u);
                    VpxCodecControlUInt(ctxPtr, (int)Vp8eEncControlId.VP8E_SET_MAX_INTRA_BITRATE_PCT, 250u);
                    VpxCodecControlUInt(ctxPtr, (int)Vp8eEncControlId.VP8E_SET_ENABLEAUTOALTREF, 0u);
                }

                _logger.LogInformation(
                    "VP8 encoder dikonfigurasi ({W}x{H}, bitrate={Kbps}kbps, CBR buf=120ms, cpuUsed=12, Q={MinQ}..{MaxQ}, threads={Threads}) => {Err}",
                    width, height, _targetKbps, _minQuantizer, _maxQuantizer, cfg.GThreads, err);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal menyetel parameter lanjutan VpxCodecEncCfg");
        }
    }

    private static void ApplyPresetValues(
        string preset,
        out int maxLongEdge,
        out int fps,
        out uint targetKbps,
        out uint minQuantizer,
        out uint maxQuantizer)
    {
        switch (preset?.Trim().ToUpperInvariant())
        {
            case "SHARP_HD":
                maxLongEdge = 1920;
                fps = 30;
                targetKbps = 5000;
                minQuantizer = 4;
                maxQuantizer = 16;
                break;
            case "ULTRA_LOW_LATENCY":
                maxLongEdge = 1600;
                fps = 60;
                targetKbps = 4000;
                minQuantizer = 5;
                maxQuantizer = 22;
                break;
            case "DATA_SAVER":
                maxLongEdge = 1366;
                fps = 24;
                targetKbps = 1600;
                minQuantizer = 6;
                maxQuantizer = 28;
                break;
            default: // BALANCED
                maxLongEdge = 1600;
                fps = 30;
                targetKbps = 3500;
                minQuantizer = 5;
                maxQuantizer = 20;
                break;
        }
    }

    private void CaptureLoop(CancellationToken ct)
    {
        using var localCapture = new Win32DesktopCapture();
        NamedPipeClientStream? capturePipe = null;
        byte[] pipeI420Buffer = Array.Empty<byte>();

        long frameCounter = 0;
        long lastServiceProbeTicks = 0;
        bool captureFailureLogged = false;
        bool wasBlocked = false;
        bool firstFrameLogged = false;
        bool usingServiceAnnounced = false;
        bool lastCursorVisible = false;
        IntPtr lastCursorHandle = IntPtr.Zero;

        // Cegah PC sleep / display power-off selama sesi pengendalian jarak jauh aktif
        NativeDesktopMethods.SetThreadExecutionState(
            NativeDesktopMethods.ES_CONTINUOUS |
            NativeDesktopMethods.ES_SYSTEM_REQUIRED |
            NativeDesktopMethods.ES_DISPLAY_REQUIRED);

        void CloseCapturePipe()
        {
            try
            {
                if (capturePipe is { IsConnected: true })
                {
                    DesktopAgentProtocol.WriteCaptureCommand(capturePipe, DesktopAgentProtocol.CaptureCmdStop, 0, 0);
                }
            }
            catch { /* ignore */ }
            try { capturePipe?.Dispose(); } catch { /* ignore */ }
            capturePipe = null;
            usingServiceAnnounced = false;
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                long frameStartTicks = Stopwatch.GetTimestamp();

                int fpsSnapshot;
                int maxEdgeSnapshot;
                lock (_encoderLock)
                {
                    fpsSnapshot = Math.Max(1, _fps);
                    maxEdgeSnapshot = _maxLongEdge;
                }

                bool hideCursor = _hideCursorInVideo;
                if (_forceCursorShapeResend)
                {
                    _forceCursorShapeResend = false;
                    lastCursorHandle = IntPtr.Zero;
                    lastCursorVisible = false;
                }
                if (OnCursorShapeChanged != null &&
                    Win32DesktopCapture.TryCaptureCursorShapeIfChanged(
                        ref lastCursorHandle,
                        ref lastCursorVisible,
                        out bool curVisible,
                        out int curW,
                        out int curH,
                        out int hotX,
                        out int hotY,
                        out byte[] curRgba))
                {
                    OnCursorShapeChanged?.Invoke(curVisible, curW, curH, hotX, hotY, curRgba);
                }

                // 1. Coba sambungkan ke service Desktop Agent bila tersedia (untuk Lock Screen & UAC)
                if (capturePipe == null || !capturePipe.IsConnected)
                {
                    long now = Environment.TickCount64;
                    if (now - lastServiceProbeTicks >= ServiceProbeIntervalMs)
                    {
                        lastServiceProbeTicks = now;
                        if (!_checkServiceStateBeforeConnect ||
                            HostServiceControl.GetServiceState() == HostServiceState.Running)
                        {
                            capturePipe = DesktopAgentProtocol.TryConnectPipe(_capturePipeName, timeoutMs: 80);
                        }
                    }
                }

                bool handledByService = false;

                // 2. Jalur Windows Service Desktop Agent (SYSTEM / Winlogon-capable, on-demand pull tanpa antrean pipe)
                if (capturePipe is { IsConnected: true })
                {
                    if (!usingServiceAnnounced)
                    {
                        usingServiceAnnounced = true;
                        OnCaptureDiagnostic?.Invoke("Capture aktif via Windows Service (Lock Screen & UAC didukung).");
                    }

                    bool pipeOk = true;
                    try
                    {
                        DesktopAgentProtocol.WriteCaptureCommand(
                            capturePipe,
                            hideCursor
                                ? DesktopAgentProtocol.CaptureCmdRequestFrameNoCursor
                                : DesktopAgentProtocol.CaptureCmdRequestFrame,
                            maxEdgeSnapshot,
                            fpsSnapshot);

                        if (!DesktopAgentProtocol.TryReadCaptureFrame(
                                capturePipe,
                                ref pipeI420Buffer,
                                out byte msgType,
                                out byte flags,
                                out int frameW,
                                out int frameH,
                                out int errCode,
                                out int payloadLen))
                        {
                            pipeOk = false;
                        }
                        else if (msgType == DesktopAgentProtocol.CaptureMsgBlocked)
                        {
                            handledByService = true;
                            wasBlocked = true;
                            if (!captureFailureLogged)
                            {
                                captureFailureLogged = true;
                                var diag = $"Service capture menunggu transisi desktop (win32Err={errCode}).";
                                _logger.LogWarning(diag);
                                OnCaptureDiagnostic?.Invoke(diag);
                            }
                            ct.WaitHandle.WaitOne(80);
                            continue;
                        }
                        else if (msgType == DesktopAgentProtocol.CaptureMsgFrameUnchanged)
                        {
                            handledByService = true;
                            wasBlocked = false;
                            captureFailureLogged = false;
                        }
                        else if (msgType == DesktopAgentProtocol.CaptureMsgFrameI420 && payloadLen > 0)
                        {
                            handledByService = true;
                            bool switched = (flags & DesktopAgentProtocol.FrameFlagDesktopSwitched) != 0;
                            if (switched || wasBlocked || captureFailureLogged)
                            {
                                _forceNextKeyFrame = true;
                                if (switched)
                                {
                                    OnCaptureDiagnostic?.Invoke("Desktop berpindah (Lock Screen/UAC/Default) — mengirim keyframe instan.");
                                }
                            }
                            captureFailureLogged = false;
                            wasBlocked = false;

                            EncodeAndEmitFrame(
                                frameW,
                                frameH,
                                pipeI420Buffer,
                                fpsSnapshot,
                                ref frameCounter,
                                ref firstFrameLogged);
                        }
                        else
                        {
                            handledByService = true;
                        }
                    }
                    catch
                    {
                        pipeOk = false;
                    }

                    if (!pipeOk)
                    {
                        CloseCapturePipe();
                        OnCaptureDiagnostic?.Invoke("Koneksi ke Windows Service capture terputus, beralih ke GDI lokal.");
                    }
                }

                // 3. Fallback GDI lokal (mode portabel)
                if (!handledByService)
                {
                    var frame = localCapture.CaptureI420Frame(
                        maxEdgeSnapshot,
                        includeCursor: !hideCursor,
                        allowSkipIfUnchanged: true,
                        forceCapture: wasBlocked || captureFailureLogged || _forceNextKeyFrame);
                    if (!frame.Success || (!frame.Unchanged && frame.I420Data == null))
                    {
                        wasBlocked = true;
                        if (!captureFailureLogged)
                        {
                            const string diag = "CaptureScreenToDib gagal (layar terkunci / UAC / desktop terisolasi).";
                            _logger.LogWarning(diag);
                            OnCaptureDiagnostic?.Invoke(diag);
                            captureFailureLogged = true;
                        }
                        localCapture.ReleaseSurfaces();
                        ct.WaitHandle.WaitOne(180);
                        continue;
                    }

                    if (captureFailureLogged || wasBlocked)
                    {
                        captureFailureLogged = false;
                        wasBlocked = false;
                        _forceNextKeyFrame = true;
                        OnCaptureDiagnostic?.Invoke("Capture layar pulih dari lock screen/UAC — mengirim keyframe instan.");
                    }

                    if (!frame.Unchanged && frame.I420Data != null)
                    {
                        EncodeAndEmitFrame(
                            frame.Width,
                            frame.Height,
                            frame.I420Data,
                            fpsSnapshot,
                            ref frameCounter,
                            ref firstFrameLogged);
                    }
                }

                double targetFrameMs = 1000.0 / fpsSnapshot;
                double elapsedMs = (Stopwatch.GetTimestamp() - frameStartTicks) * 1000.0 / Stopwatch.Frequency;
                int sleepMs = (int)Math.Floor(targetFrameMs - elapsedMs);
                if (sleepMs > 0)
                {
                    ct.WaitHandle.WaitOne(sleepMs);
                }
            }
        }
        catch (OperationCanceledException) { /* normal stop */ }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error pada loop capture layar desktop");
            OnCaptureDiagnostic?.Invoke($"Error capture loop: {ex.Message}");
        }
        finally
        {
            CloseCapturePipe();
            localCapture.ReleaseSurfaces();
            NativeDesktopMethods.SetThreadExecutionState(NativeDesktopMethods.ES_CONTINUOUS);
        }
    }

    private long _lastEmitTicks;
    private long _perfWindowStartTicks;
    private int _perfFrames;
    private double _perfEncMsSum;
    private double _perfEncMsMax;

    private void EncodeAndEmitFrame(
        int width,
        int height,
        byte[] i420Buffer,
        int fpsSnapshot,
        ref long frameCounter,
        ref bool firstFrameLogged)
    {
        long encodeStartTicks = Stopwatch.GetTimestamp();
        byte[]? encoded = null;
        lock (_encoderLock)
        {
            if (_disposed) return;

            if (_lastWidth != width || _lastHeight != height)
            {
                if (_lastWidth != 0 && _lastHeight != 0)
                {
                    RecreateEncoderLocked();
                }
                _lastWidth = width;
                _lastHeight = height;
                ConfigureVp8EncoderLocked(width, height);
                _forceNextKeyFrame = true;
            }

            // Emit keyframe awal (frame 0) & periodik tiap 15 detik agar pemulihan cepat tanpa burst berlebih di awal sesi
            bool earlyKey = frameCounter == 0;
            bool periodicKey = frameCounter > 0 && (frameCounter % (fpsSnapshot * 15) == 0);
            if (_forceNextKeyFrame || earlyKey || periodicKey)
            {
                _encoder.ForceKeyFrame();
                _forceNextKeyFrame = false;
            }

            encoded = _encoder.EncodeVideo(
                width,
                height,
                i420Buffer,
                VideoPixelFormatsEnum.I420,
                VideoCodecsEnum.VP8);
        }

        double encodeMs = (Stopwatch.GetTimestamp() - encodeStartTicks) * 1000.0 / Stopwatch.Frequency;

        if (encoded is { Length: > 0 })
        {
            long nowTicks = Stopwatch.GetTimestamp();
            long prevTicks = _lastEmitTicks;
            _lastEmitTicks = nowTicks;

            uint durationRtpUnits;
            if (prevTicks == 0)
            {
                durationRtpUnits = (uint)(90_000 / Math.Max(1, fpsSnapshot));
                _perfWindowStartTicks = nowTicks;
            }
            else
            {
                double deltaSec = (double)(nowTicks - prevTicks) / Stopwatch.Frequency;
                long rtpDelta = (long)Math.Round(deltaSec * 90_000.0);
                durationRtpUnits = (uint)Math.Clamp(rtpDelta, 900, 45_000);
            }

            _perfFrames++;
            _perfEncMsSum += encodeMs;
            if (encodeMs > _perfEncMsMax) _perfEncMsMax = encodeMs;

            if (!firstFrameLogged)
            {
                firstFrameLogged = true;
                OnCaptureDiagnostic?.Invoke($"Frame video pertama terkirim ({width}x{height}, {encoded.Length}B, enc={encodeMs:F1}ms, preset={_qualityPreset})");
            }
            else
            {
                double windowSec = (double)(nowTicks - _perfWindowStartTicks) / Stopwatch.Frequency;
                if (windowSec >= 5.0 && _perfFrames > 0)
                {
                    double actualFps = _perfFrames / windowSec;
                    double avgEnc = _perfEncMsSum / _perfFrames;
                    OnCaptureDiagnostic?.Invoke($"Perf: fps={actualFps:F1}, encAvg={avgEnc:F1}ms, encMax={_perfEncMsMax:F1}ms ({width}x{height}, {_qualityPreset})");
                    _perfWindowStartTicks = nowTicks;
                    _perfFrames = 0;
                    _perfEncMsSum = 0;
                    _perfEncMsMax = 0;
                }
            }

            OnEncodedVideoFrame?.Invoke(durationRtpUnits, encoded);
        }

        frameCounter++;
    }

    public void Dispose()
    {
        Stop();
        lock (_encoderLock)
        {
            if (_disposed) return;
            _disposed = true;
            _encoder.Dispose();
        }
    }
}
