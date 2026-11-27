using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using MultideviceRemote.Crypto;
using MultideviceRemote.Diagnostics;
using MultideviceRemote.Host;
using MultideviceRemote.Model;
using MultideviceRemote.Network;
using SIPSorcery.Net;

namespace MultideviceRemote.WebRtc;

/// <summary>
/// Koordinator sesi Mode Host (Target) pada PC Windows:
///  1. Terhubung ke signaling server & mempertahankan status online selama Host aktif
///  2. Menangani E2EE handshake masuk (e2ee_hello -> persetujuan/auto-trusted -> e2ee_ack)
///  3. Memverifikasi clientProof pada webrtc_offer sebelum memproses SDP
///  4. Membuka WebRTC RTCPeerConnection SendOnly VP8 (DesktopScreenCapturer)
///  5. Mendekripsi DataChannel control -> WindowsInputInjector (mouse/keyboard) & Ping/Pong & QualityChange
/// </summary>
public sealed class HostSessionCoordinator : IAsyncDisposable
{
    private readonly ILogger<HostSessionCoordinator> _logger;
    private readonly E2eeCryptoEngine _crypto = new();
    private readonly WindowsInputInjector _injector = new();
    private readonly object _sessionLock = new();

    private SignalingClient? _signaling;
    private CancellationTokenSource? _hostCts;
    private EphemeralIceConfig? _iceConfig;

    private string _signalingUrl = "";
    private string _apiToken = "";
    private string _myDeviceId = "";
    private string _myAlias = Environment.MachineName;
    private string _hostPassword = "";
    private bool _requireVisualApproval = true;
    private bool _allowInputControl = true;
    private string _qualityPreset = "SHARP_HD";
    private HashSet<string> _trustedDeviceIds = new(StringComparer.OrdinalIgnoreCase);

    private PendingHandshake? _pendingHandshake;
    private ActiveHostSession? _activeSession;
    private readonly List<WebRtcIcePayload> _earlyIncomingIce = new();
    private TaskCompletionSource<EphemeralIceConfig>? _iceRefreshTcs;
    private int _failedAuthAttempts;
    private volatile bool _stopping;
    private volatile bool _wasReplaced;

    public bool IsHostRunning { get; private set; }
    public bool HasActivePeer => _activeSession != null;

    // ── Events ────────────────────────────────────────────────────────────────
    public event Action<string>? OnStatusChanged;
    public event Action<bool>? OnSignalingStateChanged;
    public event Action<IncomingHostRequest>? OnIncomingRequest;
    public event Action<string, string, string>? OnPeerConnected;      // (peerId, peerAlias, fingerprint)
    public event Action<string>? OnPeerDisconnected;                 // (reason)
    public event Action<TrustedControllerEntry>? OnTrustedControllerRecorded;
    public event Action<string>? OnError;

    private sealed class PendingHandshake
    {
        public required string SessionId { get; init; }
        public required string FromId { get; init; }
        public required string FromAlias { get; init; }
        public required E2eeCryptoEngine.EphemeralHandshakeInit HostInit { get; init; }
        public required E2eeCryptoEngine.DerivedSessionKeys DerivedKeys { get; init; }
        public required string ExpectedClientProof { get; init; }
        public required string HostProof { get; init; }
    }

    private sealed class ActiveHostSession
    {
        public required string SessionId { get; init; }
        public required string PeerId { get; init; }
        public required string PeerAlias { get; init; }
        public required byte[] AesKey { get; init; }
        public required byte[] AuthKey { get; init; }
        public required string SafetyFingerprint { get; init; }
        public required RTCPeerConnection PeerConnection { get; init; }
        public required DesktopScreenCapturer Capturer { get; init; }
        public RTCDataChannel? DataChannel { get; set; }
        public RTCDataChannel? RealtimeDataChannel { get; set; }
        public CancellationTokenSource? DisconnectGraceCts;
        public volatile bool IsDisposed;
        public long LastPliTicks;
        public long OutgoingSigSeq = 1L;
        public long ExpectedSigSeq = 1L;
        public long OutgoingDcSeq = 1L;
        public long ExpectedDcSeq = 1L;
        public long ExpectedRtDcSeq = 1L;
        public readonly object OutgoingDcSendLock = new();
        public readonly SemaphoreSlim OutgoingSigSendLock = new(1, 1);
        public readonly object OutgoingIceLock = new();
        public bool AnswerSent;
        public readonly List<string> PendingOutgoingIce = new();
        public readonly object IncomingIceLock = new();
        public bool RemoteDescriptionSet;
        public readonly List<RTCIceCandidateInit> PendingIncomingIce = new();
    }

    public HostSessionCoordinator()
    {
        _logger = App.LoggerFactory.CreateLogger<HostSessionCoordinator>();
        _injector.OnInputBlockedByPrivilege += _ =>
        {
            if (_activeSession != null && HostServiceControl.GetServiceState() != HostServiceState.Running)
            {
                OnStatusChanged?.Invoke("⚠️ Input diblokir Lock Screen / UAC / jendela Admin. Aktifkan Kontrol Lock Screen (Admin) di Mode Host.");
            }
        };
    }

    // ── Public Lifecycle ──────────────────────────────────────────────────────

    public async Task StartHostAsync(
        string signalingUrl,
        string apiToken,
        string myDeviceId,
        string myAlias,
        string hostPassword,
        bool requireVisualApproval,
        bool allowInputControl,
        string qualityPreset,
        IReadOnlyList<TrustedControllerEntry> trustedControllers)
    {
        await StopHostAsync();

        _stopping = false;
        _signalingUrl = signalingUrl;
        _apiToken = apiToken;
        _myDeviceId = DeviceIdUtil.Normalize(myDeviceId);
        _myAlias = string.IsNullOrWhiteSpace(myAlias) ? Environment.MachineName : myAlias.Trim();
        UpdateHostOptions(hostPassword, requireVisualApproval, allowInputControl, qualityPreset, trustedControllers);

        _hostCts = new CancellationTokenSource();
        IsHostRunning = true;

        OnStatusChanged?.Invoke("Menghubungkan ke server signaling…");
        await ConnectSignalingInternalAsync(_hostCts.Token);
    }

    public void UpdateHostOptions(
        string hostPassword,
        bool requireVisualApproval,
        bool allowInputControl,
        string qualityPreset,
        IReadOnlyList<TrustedControllerEntry> trustedControllers)
    {
        _hostPassword = hostPassword.Trim();
        _requireVisualApproval = requireVisualApproval;
        _allowInputControl = allowInputControl;
        _qualityPreset = string.IsNullOrWhiteSpace(qualityPreset) ? "BALANCED" : qualityPreset;
        _trustedDeviceIds = trustedControllers
            .Select(t => DeviceIdUtil.Normalize(t.DeviceId))
            .Where(id => id.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _activeSession?.Capturer.UpdateQualityPreset(_qualityPreset);
    }

    public async Task StopHostAsync()
    {
        _stopping = true;
        IsHostRunning = false;

        _hostCts?.Cancel();
        _hostCts?.Dispose();
        _hostCts = null;

        await DisconnectActivePeerAsync("Host menonaktifkan Mode Host.");
        ClearPendingHandshake(disposeAll: true);

        if (_signaling != null)
        {
            await _signaling.DisposeAsync();
            _signaling = null;
        }

        OnSignalingStateChanged?.Invoke(false);
        OnStatusChanged?.Invoke("Mode Host nonaktif.");
    }

    /// <summary>Hentikan seluruh resource Host secara sinkron saat aplikasi ditutup.</summary>
    public void ForceStopForExit()
    {
        _stopping = true;
        IsHostRunning = false;

        try { _hostCts?.Cancel(); } catch { /* ignore */ }
        try { _hostCts?.Dispose(); } catch { /* ignore */ }
        _hostCts = null;

        ActiveHostSession? session;
        lock (_sessionLock)
        {
            session = _activeSession;
            _activeSession = null;
        }
        if (session != null)
        {
            DisposeActiveSessionResources(session);
        }
        _injector.ReleaseHeldButtons();

        ClearPendingHandshake(disposeAll: true);
        var sig = _signaling;
        _signaling = null;
        if (sig != null)
        {
            _ = Task.Run(async () => await sig.DisposeAsync());
        }
    }

    public async Task DisconnectActivePeerAsync(string reason = "Host memutus koneksi pengendali.")
    {
        ActiveHostSession? session;
        lock (_sessionLock)
        {
            session = _activeSession;
            _activeSession = null;
        }

        if (session == null) return;

        if (_signaling != null)
        {
            try
            {
                await _signaling.SendSessionEndAsync(session.PeerId, session.SessionId, reason);
            }
            catch { /* ignore */ }
        }

        DisposeActiveSessionResources(session);
        _injector.ReleaseHeldButtons();
        OnPeerDisconnected?.Invoke(reason);
        if (IsHostRunning)
        {
            OnStatusChanged?.Invoke("Menunggu koneksi terenkripsi E2EE…");
        }
    }

    public async Task ApprovePendingAsync()
    {
        var pending = _pendingHandshake;
        if (pending == null || _signaling == null) return;

        RecordTrustedController(pending.FromId, pending.FromAlias, pending.DerivedKeys.SafetyFingerprint);
        await SendAckForPendingAsync(pending);
    }

    public async Task RejectPendingAsync()
    {
        var pending = _pendingHandshake;
        if (pending == null) return;

        ClearPendingHandshake(disposeAll: true);

        if (_signaling != null)
        {
            await _signaling.SendE2eeRejectAsync(
                targetId: pending.FromId,
                sessionId: pending.SessionId,
                reason: "USER_DECLINED",
                message: "Pemilik perangkat menolak permintaan akses."
            );
        }

        if (IsHostRunning)
        {
            OnStatusChanged?.Invoke("Permintaan ditolak. Menunggu koneksi masuk…");
        }
    }

    // ── Signaling Connection & Reconnect ──────────────────────────────────────

    private async Task ConnectSignalingInternalAsync(CancellationToken ct)
    {
        var sig = new SignalingClient(_signalingUrl, _apiToken);
        _signaling = sig;

        sig.OnRegistered += ice =>
        {
            _iceConfig = ice;
            TaskCompletionSource<EphemeralIceConfig>? refreshTcs;
            lock (_sessionLock)
            {
                refreshTcs = _iceRefreshTcs;
            }
            refreshTcs?.TrySetResult(ice);
            OnSignalingStateChanged?.Invoke(true);
            AppendSessionLog($"Signaling registered (iceServers={ice.IceServers.Count}, expiresAtMs={ice.ExpiresAtMs})");
            if (_activeSession == null)
            {
                OnStatusChanged?.Invoke($"Standby • Siap dikendalikan (ID: {DeviceIdUtil.Format(_myDeviceId)})");
            }
        };

        sig.OnE2eeHello += hello => _ = HandleIncomingHelloAsync(hello);
        sig.OnWebRtcOffer += offer => _ = HandleIncomingOfferAsync(offer);
        sig.OnWebRtcIce += ice => HandleIncomingIce(ice);

        sig.OnSessionEndedWithId += (sessionId, reason) =>
        {
            if (_pendingHandshake != null && (string.IsNullOrEmpty(sessionId) || _pendingHandshake.SessionId == sessionId))
            {
                ClearPendingHandshake(disposeAll: true);
                OnStatusChanged?.Invoke("Permintaan dibatalkan pengendali. Menunggu koneksi masuk…");
                return;
            }
            if (_activeSession != null && (string.IsNullOrEmpty(sessionId) || _activeSession.SessionId == sessionId))
            {
                CleanupActivePeerFromEvent(reason);
            }
        };

        sig.OnError += err =>
        {
            _logger.LogWarning("Host signaling error: {Err}", err);
            OnError?.Invoke(err);
        };

        sig.OnReplaced += _ =>
        {
            _wasReplaced = true;
            AppendSessionLog("Signaling replaced oleh koneksi lain; menunda reconnect 10 detik.");
        };

        sig.OnDisconnected += () =>
        {
            OnSignalingStateChanged?.Invoke(false);
            if (!_stopping && IsHostRunning && !ct.IsCancellationRequested)
            {
                OnStatusChanged?.Invoke("Signaling terputus. Menghubungkan ulang…");
                _ = ReconnectAfterDelayAsync(ct);
            }
        };

        try
        {
            await sig.ConnectAsync(_myDeviceId, _myAlias, ct);
        }
        catch (OperationCanceledException) { /* stopped */ }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal menghubungkan Host ke signaling server");
            OnSignalingStateChanged?.Invoke(false);
            OnError?.Invoke($"Gagal terhubung ke signaling: {ex.Message}");
            if (!_stopping && IsHostRunning && !ct.IsCancellationRequested)
            {
                _ = ReconnectAfterDelayAsync(ct);
            }
        }
    }

    private async Task ReconnectAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            int delaySeconds = _wasReplaced ? 10 : 3;
            _wasReplaced = false;
            await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct);
            if (_stopping || !IsHostRunning || ct.IsCancellationRequested) return;

            if (_signaling != null)
            {
                await _signaling.DisposeAsync();
                _signaling = null;
            }
            await ConnectSignalingInternalAsync(ct);
        }
        catch (OperationCanceledException) { /* stopped */ }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Host reconnect gagal");
        }
    }

    // ── E2EE Handshake (Host Side) ────────────────────────────────────────────

    private async Task HandleIncomingHelloAsync(E2eeHelloPayload hello)
    {
        if (!IsHostRunning || _signaling == null) return;

        if (_activeSession != null || _pendingHandshake != null)
        {
            await _signaling.SendE2eeRejectAsync(
                targetId: hello.FromId,
                sessionId: hello.SessionId,
                reason: "HOST_NOT_READY",
                message: "PC Host sedang dalam sesi atau menunggu konfirmasi lain."
            );
            return;
        }

        E2eeCryptoEngine.EphemeralHandshakeInit? hostInit = null;
        E2eeCryptoEngine.DerivedSessionKeys derived;
        try
        {
            hostInit = _crypto.CreateEphemeralInit();
            derived = _crypto.DeriveSessionKeys(
                localKeyPair: hostInit.KeyPair,
                remotePublicKeyB64: hello.ControllerPubKeyB64,
                controllerNonceB64: hello.ControllerNonceB64,
                hostNonceB64: hostInit.NonceB64,
                sessionPassword: _hostPassword,
                isController: false
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal memproses e2ee_hello dari {FromId}", hello.FromId);
            hostInit?.KeyPair.Dispose();
            return;
        }

        var expectedClientProof = _crypto.ComputeRoleProof(derived.AuthConfirmKey, "CLIENT", hello.SessionId);
        var hostProof = _crypto.ComputeRoleProof(derived.AuthConfirmKey, "HOST", hello.SessionId);

        var pending = new PendingHandshake
        {
            SessionId = hello.SessionId,
            FromId = hello.FromId,
            FromAlias = hello.ControllerAlias,
            HostInit = hostInit,
            DerivedKeys = derived,
            ExpectedClientProof = expectedClientProof,
            HostProof = hostProof
        };
        _pendingHandshake = pending;

        bool isTrusted = _trustedDeviceIds.Contains(DeviceIdUtil.Normalize(hello.FromId));
        if (_requireVisualApproval && !isTrusted)
        {
            _logger.LogInformation("Meminta persetujuan masuk dari {Alias} ({Id})", hello.ControllerAlias, hello.FromId);
            OnStatusChanged?.Invoke($"Permintaan koneksi dari {hello.ControllerAlias}…");
            OnIncomingRequest?.Invoke(new IncomingHostRequest(
                SessionId: hello.SessionId,
                FromDeviceId: hello.FromId,
                FromAlias: hello.ControllerAlias,
                SafetyFingerprint: derived.SafetyFingerprint
            ));
        }
        else
        {
            _logger.LogInformation("Auto-approve pengendali terpercaya: {Alias} ({Id})", hello.ControllerAlias, hello.FromId);
            RecordTrustedController(hello.FromId, hello.ControllerAlias, derived.SafetyFingerprint);
            await SendAckForPendingAsync(pending);
        }
    }

    private async Task SendAckForPendingAsync(PendingHandshake pending)
    {
        if (_signaling == null) return;
        OnStatusChanged?.Invoke($"Handshake E2EE dengan {pending.FromAlias}…");
        await _signaling.SendE2eeAckAsync(
            targetId: pending.FromId,
            sessionId: pending.SessionId,
            pubKeyB64: pending.HostInit.PublicKeyB64,
            nonceB64: pending.HostInit.NonceB64,
            hostProofB64: pending.HostProof,
            alias: _myAlias
        );
    }

    // ── WebRTC Offer / Answer / ICE ───────────────────────────────────────────

    private async Task HandleIncomingOfferAsync(WebRtcOfferPayload offer)
    {
        var pending = _pendingHandshake;
        if (pending == null || pending.SessionId != offer.SessionId || _signaling == null)
            return;

        if (!_crypto.VerifyProofConstantTime(pending.ExpectedClientProof, offer.ClientProofB64))
        {
            _failedAuthAttempts++;
            int backoffMs = Math.Min(_failedAuthAttempts * 500, 4000);
            _logger.LogWarning("ClientProof tidak cocok dari {FromId} (attempt={Attempt})", offer.FromId, _failedAuthAttempts);
            await Task.Delay(backoffMs);

            await _signaling.SendE2eeRejectAsync(
                targetId: offer.FromId,
                sessionId: offer.SessionId,
                reason: "AUTH_FAILED",
                message: "Kata sandi sesi tidak cocok."
            );
            ClearPendingHandshake(disposeAll: true);
            if (IsHostRunning)
            {
                OnStatusChanged?.Invoke("Otentikasi pengendali gagal. Menunggu koneksi masuk…");
            }
            return;
        }
        _failedAuthAttempts = 0;

        string sdpString;
        long incomingSeq;
        try
        {
            var (seq, plainJson) = _crypto.DecryptBase64ToText(
                aesKey: pending.DerivedKeys.AesSessionKey,
                payloadB64: offer.EncryptedSdpB64,
                expectedDirection: E2eeCryptoEngine.DirControllerToHost,
                minSequenceNumber: 1L
            );
            incomingSeq = seq;
            var node = JsonNode.Parse(plainJson);
            sdpString = node?["sdp"]?.GetValue<string>() ?? "";
            if (string.IsNullOrEmpty(sdpString))
                throw new InvalidOperationException("SDP offer kosong.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal mendekripsi WebRTC offer dari {FromId}", offer.FromId);
            ClearPendingHandshake(disposeAll: true);
            return;
        }

        // Pastikan kredensial TURN ephemeral belum kadaluwarsa sebelum membangun RTCPeerConnection
        await EnsureFreshIceConfigAsync();

        var hostCt = _hostCts?.Token ?? CancellationToken.None;
        var iceServers = await IceServerHelper.BuildSipSorceryIceServersAsync(_iceConfig, _logger, hostCt);

        lock (_sessionLock)
        {
            if (_stopping || !IsHostRunning || _pendingHandshake != pending)
                return;
        }

        AppendSessionLog($"[Host] ICE config prepared ({iceServers.Count} servers: {string.Join(", ", iceServers.Select(s => s.urls))})");
        var pc = IceServerHelper.CreateSipSorceryPeerConnection(iceServers, _logger);
        var capturer = new DesktopScreenCapturer(_qualityPreset);

        var activeSession = new ActiveHostSession
        {
            SessionId = pending.SessionId,
            PeerId = pending.FromId,
            PeerAlias = pending.FromAlias,
            AesKey = pending.DerivedKeys.AesSessionKey,
            AuthKey = pending.DerivedKeys.AuthConfirmKey,
            SafetyFingerprint = pending.DerivedKeys.SafetyFingerprint,
            PeerConnection = pc,
            Capturer = capturer,
            ExpectedSigSeq = incomingSeq + 1L
        };

        bool promoted = false;
        lock (activeSession.IncomingIceLock)
        {
            List<WebRtcIcePayload> earlyIce;
            lock (_sessionLock)
            {
                if (!_stopping && IsHostRunning && _pendingHandshake == pending)
                {
                    earlyIce = _earlyIncomingIce.Where(i => i.SessionId == pending.SessionId).ToList();
                    _earlyIncomingIce.Clear();
                    _pendingHandshake = null;
                    _activeSession = activeSession;
                    promoted = true;
                }
                else
                {
                    earlyIce = new List<WebRtcIcePayload>();
                }
            }

            if (promoted)
            {
                foreach (var early in earlyIce)
                {
                    DecryptAndQueueOrApplyIncomingIceLocked(activeSession, early, out _);
                }
            }
        }

        if (!promoted)
        {
            try { capturer.Dispose(); } catch { /* ignore */ }
            try { pc.close(); } catch { /* ignore */ }
            try { pc.Dispose(); } catch { /* ignore */ }
            return;
        }

        pending.HostInit.KeyPair.Dispose();

        RecordTrustedController(pending.FromId, pending.FromAlias, pending.DerivedKeys.SafetyFingerprint);

        // Track Video SendOnly (VP8 via VpxVideoEncoder)
        var videoTrack = new MediaStreamTrack(
            capturer.GetVideoSourceFormats(),
            MediaStreamStatusEnum.SendOnly
        );
        pc.addTrack(videoTrack);

        capturer.OnCaptureDiagnostic += msg => AppendSessionLog($"[Capturer] {msg}");
        capturer.OnCursorShapeChanged += (visible, width, height, hotX, hotY, rgbaBytes) =>
        {
            var dc = activeSession.DataChannel;
            if (dc != null)
            {
                SendCursorShape(dc, activeSession, visible, width, height, hotX, hotY, rgbaBytes);
            }
        };

        pc.OnReceiveReport += (_, mediaType, rtcp) =>
        {
            if (_activeSession != activeSession || activeSession.IsDisposed) return;
            if (mediaType != SDPMediaTypesEnum.video || rtcp?.Feedback == null) return;

            var psfbType = rtcp.Feedback.Header.PayloadFeedbackMessageType;
            if (psfbType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR)
            {
                long nowTicks = Environment.TickCount64;
                long prevTicks = Interlocked.Read(ref activeSession.LastPliTicks);
                if (nowTicks - prevTicks >= 500 &&
                    Interlocked.CompareExchange(ref activeSession.LastPliTicks, nowTicks, prevTicks) == prevTicks)
                {
                    _logger.LogDebug("RTCP {FeedbackType} diterima, memicu ForceKeyFrame", psfbType);
                    activeSession.Capturer.ForceKeyFrame();
                }
            }
        };

        capturer.OnEncodedVideoFrame += (duration, encoded) =>
        {
            try
            {
                if (_activeSession == activeSession && pc.connectionState == RTCPeerConnectionState.connected)
                {
                    pc.SendVideo(duration, encoded);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "SendVideo skip saat sesi menutup");
            }
        };

        pc.ondatachannel += dc => BindDataChannel(dc, activeSession);

        pc.onicecandidate += candidate =>
        {
            if (candidate == null || string.IsNullOrWhiteSpace(candidate.candidate)) return;
            if (_activeSession != activeSession || _signaling == null) return;

            AppendSessionLog($"[Host] Local ICE candidate: {candidate.ToShortString()}");

            var iceJson = JsonSerializer.Serialize(new
            {
                sdpMid = candidate.sdpMid ?? "",
                sdpMLineIndex = candidate.sdpMLineIndex,
                sdp = candidate.candidate
            });

            bool sendNow;
            lock (activeSession.OutgoingIceLock)
            {
                if (activeSession.AnswerSent)
                {
                    sendNow = true;
                }
                else
                {
                    activeSession.PendingOutgoingIce.Add(iceJson);
                    sendNow = false;
                }
            }

            if (sendNow)
            {
                _ = SendLocalIceCandidateSerializedAsync(activeSession, iceJson);
            }
        };

        pc.onicegatheringstatechange += gatherState =>
        {
            if (_activeSession != activeSession) return;
            AppendSessionLog($"ICE gathering state={gatherState} (peer={activeSession.PeerAlias}, id={activeSession.PeerId})");
        };

        pc.oniceconnectionstatechange += iceState =>
        {
            if (_activeSession != activeSession) return;
            _logger.LogInformation("Host ICE connection state: {IceState}", iceState);
            AppendSessionLog($"ICE connection state={iceState} (peer={activeSession.PeerAlias}, id={activeSession.PeerId})");
        };

        pc.onconnectionstatechange += state =>
        {
            if (_activeSession != activeSession) return;
            _logger.LogInformation("Host PeerConnection state: {State}", state);
            AppendSessionLog($"PeerConnection state={state} (peer={activeSession.PeerAlias}, id={activeSession.PeerId})");

            if (state == RTCPeerConnectionState.connected)
            {
                CancelDisconnectGrace(activeSession);
                capturer.Start();
                capturer.ForceKeyFrame();
                OnStatusChanged?.Invoke($"🟢 Tersambung dengan {activeSession.PeerAlias}");
                OnPeerConnected?.Invoke(activeSession.PeerId, activeSession.PeerAlias, activeSession.SafetyFingerprint);
            }
            else if (state == RTCPeerConnectionState.disconnected)
            {
                // WebRTC DISCONNECTED bersifat transien (misal gangguan Wi-Fi singkat); beri grace period 12 detik untuk pulih otomatis
                OnStatusChanged?.Invoke($"🟡 Koneksi tidak stabil dengan {activeSession.PeerAlias} • Menunggu pemulihan…");
                ScheduleDisconnectGrace(activeSession);
            }
            else if (state == RTCPeerConnectionState.failed ||
                     state == RTCPeerConnectionState.closed)
            {
                CancelDisconnectGrace(activeSession);
                CleanupActivePeerFromEvent($"Koneksi WebRTC {state}");
            }
        };

        try
        {
            var setResult = pc.setRemoteDescription(new RTCSessionDescriptionInit
            {
                type = RTCSdpType.offer,
                sdp = sdpString
            });
            if (setResult != SetDescriptionResultEnum.OK)
            {
                throw new InvalidOperationException($"setRemoteDescription gagal: {setResult}");
            }

            List<RTCIceCandidateInit> bufferedRemoteIce;
            lock (activeSession.IncomingIceLock)
            {
                activeSession.RemoteDescriptionSet = true;
                bufferedRemoteIce = new List<RTCIceCandidateInit>(activeSession.PendingIncomingIce);
                activeSession.PendingIncomingIce.Clear();
            }

            foreach (var remoteIce in bufferedRemoteIce)
            {
                if (_activeSession != activeSession || activeSession.IsDisposed) break;
                if (!IceServerHelper.ShouldAcceptRemoteIceCandidate(remoteIce.candidate, out var skipReason))
                {
                    AppendSessionLog($"[Host] Skip remote ICE candidate ({skipReason}): {remoteIce.candidate}");
                    continue;
                }
                try
                {
                    pc.addIceCandidate(remoteIce);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Gagal menambahkan buffered ICE candidate ke PeerConnection");
                }
            }

            var answer = pc.createAnswer();
            await pc.setLocalDescription(answer);

            var answerJson = JsonSerializer.Serialize(new
            {
                sdpType = "answer",
                sdp = answer.sdp
            });

            await activeSession.OutgoingSigSendLock.WaitAsync();
            try
            {
                if (_activeSession != activeSession || activeSession.IsDisposed || _signaling == null)
                    return;

                long answerSeq = Interlocked.Increment(ref activeSession.OutgoingSigSeq) - 1L;
                var encryptedAnswer = _crypto.EncryptTextToBase64(
                    aesKey: activeSession.AesKey,
                    text: answerJson,
                    sequenceNumber: answerSeq,
                    direction: E2eeCryptoEngine.DirHostToController
                );

                await _signaling.SendEncryptedAnswerAsync(activeSession.PeerId, activeSession.SessionId, encryptedAnswer);
            }
            finally
            {
                activeSession.OutgoingSigSendLock.Release();
            }

            List<string> bufferedLocalIce;
            lock (activeSession.OutgoingIceLock)
            {
                activeSession.AnswerSent = true;
                bufferedLocalIce = new List<string>(activeSession.PendingOutgoingIce);
                activeSession.PendingOutgoingIce.Clear();
            }

            foreach (var localIceJson in bufferedLocalIce)
            {
                await SendLocalIceCandidateSerializedAsync(activeSession, localIceJson);
            }

            if (_activeSession == activeSession)
            {
                OnStatusChanged?.Invoke($"Mengirim WebRTC answer ke {activeSession.PeerAlias}…");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal membuat atau mengirim WebRTC answer");
            CleanupActivePeerFromEvent($"Gagal menegosiasikan WebRTC: {ex.Message}");
        }
    }

    private void HandleIncomingIce(WebRtcIcePayload ice)
    {
        ActiveHostSession? session;
        lock (_sessionLock)
        {
            session = _activeSession;
            if (session == null || session.SessionId != ice.SessionId)
            {
                var pending = _pendingHandshake;
                if (pending != null && pending.SessionId == ice.SessionId)
                {
                    _earlyIncomingIce.Add(ice);
                }
                return;
            }
        }

        if (session.IsDisposed) return;

        RTCIceCandidateInit? immediateCandidate;
        lock (session.IncomingIceLock)
        {
            if (session.IsDisposed || _activeSession != session) return;
            DecryptAndQueueOrApplyIncomingIceLocked(session, ice, out immediateCandidate);
        }

        if (immediateCandidate != null && !session.IsDisposed && _activeSession == session)
        {
            if (!IceServerHelper.ShouldAcceptRemoteIceCandidate(immediateCandidate.candidate, out var skipReason))
            {
                AppendSessionLog($"[Host] Skip remote ICE candidate ({skipReason}): {immediateCandidate.candidate}");
                return;
            }
            try
            {
                session.PeerConnection.addIceCandidate(immediateCandidate);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Gagal menambahkan ICE candidate ke PeerConnection");
            }
        }
    }

    private void DecryptAndQueueOrApplyIncomingIceLocked(
        ActiveHostSession session,
        WebRtcIcePayload ice,
        out RTCIceCandidateInit? immediateCandidate)
    {
        immediateCandidate = null;
        if (session.IsDisposed) return;

        try
        {
            long expected = session.ExpectedSigSeq;
            var (seq, plainJson) = _crypto.DecryptBase64ToText(
                aesKey: session.AesKey,
                payloadB64: ice.EncryptedCandidateB64,
                expectedDirection: E2eeCryptoEngine.DirControllerToHost,
                minSequenceNumber: expected
            );
            session.ExpectedSigSeq = seq + 1L;

            var node = JsonNode.Parse(plainJson);
            var sdp = node?["sdp"]?.GetValue<string>() ?? "";
            var sdpMid = node?["sdpMid"]?.GetValue<string>() ?? "";
            var sdpMLineIndex = node?["sdpMLineIndex"]?.GetValue<ushort>() ?? 0;

            var candidateInit = new RTCIceCandidateInit
            {
                candidate = sdp,
                sdpMid = sdpMid,
                sdpMLineIndex = sdpMLineIndex
            };

            if (session.RemoteDescriptionSet)
            {
                immediateCandidate = candidateInit;
            }
            else
            {
                session.PendingIncomingIce.Add(candidateInit);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal memproses ICE candidate dari controller");
        }
    }

    private async Task SendLocalIceCandidateSerializedAsync(ActiveHostSession session, string iceJson)
    {
        await session.OutgoingSigSendLock.WaitAsync();
        try
        {
            if (session.IsDisposed || _activeSession != session || _signaling == null) return;

            long seq = Interlocked.Increment(ref session.OutgoingSigSeq) - 1L;
            var encrypted = _crypto.EncryptTextToBase64(
                aesKey: session.AesKey,
                text: iceJson,
                sequenceNumber: seq,
                direction: E2eeCryptoEngine.DirHostToController
            );
            await _signaling.SendEncryptedIceCandidateAsync(session.PeerId, encrypted, session.SessionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal mengenkripsi/mengirim ICE candidate Host");
        }
        finally
        {
            session.OutgoingSigSendLock.Release();
        }
    }

    private void BindDataChannel(RTCDataChannel dc, ActiveHostSession session)
    {
        bool isRealtime = dc.label?.EndsWith("-rt", StringComparison.OrdinalIgnoreCase) == true;
        if (isRealtime)
        {
            session.RealtimeDataChannel = dc;
            dc.onopen += () =>
            {
                _logger.LogInformation("Host Realtime DataChannel '{Label}' terbuka (unordered).", dc.label);
                AppendSessionLog($"[Host] DataChannel realtime '{dc.label}' terbuka (ordered={dc.ordered}, maxRetransmits={dc.maxRetransmits}).");
            };
            dc.onmessage += (_, _, data) =>
            {
                if (_activeSession != session) return;

                try
                {
                    long expected = Interlocked.Read(ref session.ExpectedRtDcSeq);
                    var (seq, plain) = _crypto.DecryptEnvelope(
                        aesKey: session.AesKey,
                        envelope: data,
                        expectedDirection: E2eeCryptoEngine.DirControllerToHost,
                        minSequenceNumber: expected
                    );
                    Interlocked.Exchange(ref session.ExpectedRtDcSeq, seq + 1L);

                    var packet = ControlPacketCodec.Decode(plain);
                    if (packet != null)
                    {
                        HandleDecodedControlPacket(session.DataChannel ?? dc, session, packet);
                    }
                }
                catch
                {
                    // Drop stale/out-of-order unreliable packets silently without blocking newer input.
                }
            };
            return;
        }

        session.DataChannel = dc;

        dc.onopen += () =>
        {
            _logger.LogInformation("Host DataChannel '{Label}' terbuka.", dc.label);
            AppendSessionLog($"[Host] DataChannel kontrol '{dc.label}' terbuka (ordered={dc.ordered}).");
            session.Capturer.ForceKeyFrame();
            session.Capturer.RequestCursorShapeResend();
        };

        dc.onmessage += (_, _, data) =>
        {
            if (_activeSession != session) return;

            try
            {
                long expected = Interlocked.Read(ref session.ExpectedDcSeq);
                var (seq, plain) = _crypto.DecryptEnvelope(
                    aesKey: session.AesKey,
                    envelope: data,
                    expectedDirection: E2eeCryptoEngine.DirControllerToHost,
                    minSequenceNumber: expected
                );
                Interlocked.Exchange(ref session.ExpectedDcSeq, seq + 1L);

                var packet = ControlPacketCodec.Decode(plain);
                if (packet != null)
                {
                    HandleDecodedControlPacket(dc, session, packet);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gagal memproses paket kontrol masuk DataChannel");
            }
        };
    }

    private void HandleDecodedControlPacket(RTCDataChannel reliableChannel, ActiveHostSession session, RemoteControlPacket packet)
    {
        if (packet is HeartbeatPingPacket ping)
        {
            SendPong(reliableChannel, session, ping.SentEpochMs);
        }
        else if (packet is QualityChangePacket quality)
        {
            _qualityPreset = quality.Preset;
            session.Capturer.UpdateQualityPreset(quality.Preset);
        }
        else if (packet is CursorModePacket cursorMode)
        {
            session.Capturer.SetCursorHiddenInVideo(cursorMode.HideInVideo);
            if (cursorMode.HideInVideo)
            {
                session.Capturer.RequestCursorShapeResend();
            }
        }
        else if (_allowInputControl)
        {
            _injector.Execute(packet);
        }
    }

    private void SendPong(RTCDataChannel dc, ActiveHostSession session, long sentEpochMs) =>
        SendReliablePacket(dc, session, RemoteControlPacket.Pong(sentEpochMs));

    private void SendCursorShape(
        RTCDataChannel dc,
        ActiveHostSession session,
        bool visible,
        int width,
        int height,
        int hotX,
        int hotY,
        byte[] rgbaBytes) =>
        SendReliablePacket(
            dc,
            session,
            RemoteControlPacket.CursorShape(
                visible,
                width,
                height,
                hotX,
                hotY,
                rgbaBytes.Length > 0 ? Convert.ToBase64String(rgbaBytes) : string.Empty));

    private void SendReliablePacket(RTCDataChannel dc, ActiveHostSession session, RemoteControlPacket packet)
    {
        if (session.IsDisposed || dc.readyState != RTCDataChannelState.open) return;

        try
        {
            lock (session.OutgoingDcSendLock)
            {
                if (session.IsDisposed || dc.readyState != RTCDataChannelState.open) return;
                byte[] plain = ControlPacketCodec.Encode(packet);
                long seq = Interlocked.Increment(ref session.OutgoingDcSeq) - 1L;
                byte[] encrypted = _crypto.EncryptEnvelope(
                    aesKey: session.AesKey,
                    plaintext: plain,
                    sequenceNumber: seq,
                    direction: E2eeCryptoEngine.DirHostToController
                );
                dc.send(encrypted);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Gagal mengirim paket {Type} via DataChannel", packet.GetType().Name);
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task EnsureFreshIceConfigAsync()
    {
        var sig = _signaling;
        if (sig == null) return;

        var currentIce = _iceConfig;
        if (currentIce != null && !currentIce.IsExpired()) return;

        var tcs = new TaskCompletionSource<EphemeralIceConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sessionLock)
        {
            _iceRefreshTcs = tcs;
        }

        try
        {
            AppendSessionLog("Kredensial TURN/ICE mendekati atau melewati masa berlaku; mengirim ulang register ke signaling…");
            bool sent = await sig.RefreshRegistrationAsync();
            if (!sent) return;

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMilliseconds(2500)));
            if (completed == tcs.Task)
            {
                _iceConfig = await tcs.Task;
            }
            else
            {
                _logger.LogWarning("Timeout 2500ms menunggu refresh kredensial ICE dari signaling server.");
                AppendSessionLog("Timeout 2500ms menunggu refresh kredensial ICE dari signaling.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal menyegarkan kredensial ICE dari signaling");
        }
        finally
        {
            lock (_sessionLock)
            {
                if (ReferenceEquals(_iceRefreshTcs, tcs))
                {
                    _iceRefreshTcs = null;
                }
            }
        }
    }

    private void RecordTrustedController(string deviceId, string alias, string fingerprint)
    {
        var normalized = DeviceIdUtil.Normalize(deviceId);
        if (normalized.Length == 0) return;

        _trustedDeviceIds.Add(normalized);
        OnTrustedControllerRecorded?.Invoke(new TrustedControllerEntry(
            DeviceId: deviceId,
            Alias: alias,
            LastConnectedEpochMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            LastFingerprint: fingerprint
        ));
    }

    private void ScheduleDisconnectGrace(ActiveHostSession session)
    {
        var nextCts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref session.DisconnectGraceCts, nextCts);
        if (prevCts != null)
        {
            try { prevCts.Cancel(); } catch { /* ignore */ }
            try { prevCts.Dispose(); } catch { /* ignore */ }
        }

        var token = nextCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(12), token);
                if (token.IsCancellationRequested) return;
                if (_activeSession == session &&
                    session.PeerConnection.connectionState != RTCPeerConnectionState.connected)
                {
                    AppendSessionLog($"Disconnect grace timeout (12s) -> memutus sesi peer={session.PeerAlias} state={session.PeerConnection.connectionState}");
                    CleanupActivePeerFromEvent("Koneksi WebRTC terputus (timeout pemulihan 12 detik)");
                }
            }
            catch (OperationCanceledException) { /* recovered or closed */ }
        }, token);
    }

    private static void CancelDisconnectGrace(ActiveHostSession session)
    {
        var cts = Interlocked.Exchange(ref session.DisconnectGraceCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            try { cts.Dispose(); } catch { /* ignore */ }
        }
    }

    private static void AppendSessionLog(string message) => SessionLogWriter.Append(message);

    private void CleanupActivePeerFromEvent(string reason)
    {
        ActiveHostSession? session;
        lock (_sessionLock)
        {
            session = _activeSession;
            _activeSession = null;
        }

        if (session == null) return;

        AppendSessionLog($"Session ended (peer={session.PeerAlias}): {reason}");
        DisposeActiveSessionResources(session);
        _injector.ReleaseHeldButtons();
        OnPeerDisconnected?.Invoke(reason);
        if (IsHostRunning)
        {
            OnStatusChanged?.Invoke($"Standby • Siap dikendalikan (ID: {DeviceIdUtil.Format(_myDeviceId)})");
        }
    }

    private static void DisposeActiveSessionResources(ActiveHostSession session)
    {
        session.IsDisposed = true;
        CancelDisconnectGrace(session);
        try { session.Capturer.Dispose(); } catch { /* ignore */ }
        try { session.PeerConnection.close(); } catch { /* ignore */ }
        try { session.PeerConnection.Dispose(); } catch { /* ignore */ }
        CryptoUtils.SecureWipe(session.AesKey);
        CryptoUtils.SecureWipe(session.AuthKey);
    }

    private void ClearPendingHandshake(bool disposeAll)
    {
        PendingHandshake? pending;
        TaskCompletionSource<EphemeralIceConfig>? refreshTcs;
        lock (_sessionLock)
        {
            pending = _pendingHandshake;
            _pendingHandshake = null;
            _earlyIncomingIce.Clear();
            refreshTcs = _iceRefreshTcs;
            _iceRefreshTcs = null;
        }
        refreshTcs?.TrySetCanceled();
        if (pending == null || !disposeAll) return;

        try { pending.HostInit.KeyPair.Dispose(); } catch { /* ignore */ }
        CryptoUtils.SecureWipe(pending.DerivedKeys.AesSessionKey);
        CryptoUtils.SecureWipe(pending.DerivedKeys.AuthConfirmKey);
    }

    public async ValueTask DisposeAsync()
    {
        await StopHostAsync();
        _injector.Dispose();
    }
}
