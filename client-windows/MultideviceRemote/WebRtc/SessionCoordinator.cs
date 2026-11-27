using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;
using MultideviceRemote.Crypto;
using MultideviceRemote.Diagnostics;
using MultideviceRemote.Model;
using MultideviceRemote.Network;
using MultideviceRemote.Rendering;
using SIPSorcery.Net;
using SIPSorceryMedia.Encoders;
using SIPSorceryMedia.Windows;

namespace MultideviceRemote.WebRtc;

/// <summary>
/// Koordinator sesi remote Windows Controller end-to-end:
///  1. Signaling WebSocket -> Register & dapatkan ephemeral ICE servers
///  2. E2EE Handshake -> e2ee_hello (ECDH P-256 + Nonce) -> e2ee_ack -> verifikasi hostProof
///  3. WebRTC RTCPeerConnection -> MediaStreamTrack (RecvOnly) + WindowsVideoEndPoint
///  4. Enkripsi SDP Offer & Answer + ICE Candidates (AES-256-GCM envelope dengan sequence tracking)
///  5. WebRTC DataChannel "control" -> kirim Touch, Swipe, SystemKey binary envelope
///  6. Video Frame Sink -> VideoFrameRenderer -> SwapChainPanel (WriteableBitmap)
/// </summary>
public sealed class SessionCoordinator : IAsyncDisposable
{
    private readonly ILogger<SessionCoordinator> _logger;
    private readonly string _signalingUrl;
    private readonly string _apiToken;
    private readonly string _myDeviceId;
    private readonly string _myAlias;
    private readonly string _targetDeviceId;
    private readonly string _targetPassword;
    private readonly SwapChainPanel _swapChainPanel;

    private SignalingClient? _signaling;
    private RTCPeerConnection? _peerConnection;
    private RTCDataChannel? _dataChannel;
    private RTCDataChannel? _realtimeDataChannel;
    private WindowsVideoEndPoint? _videoEndPoint;
    private VideoFrameRenderer? _renderer;

    private readonly E2eeCryptoEngine _crypto = new();
    private E2eeCryptoEngine.EphemeralHandshakeInit? _myInit;
    private E2eeCryptoEngine.DerivedSessionKeys? _sessionKeys;
    private string _sessionId = Guid.NewGuid().ToString("N")[..8];

    // Sequence numbers (mirrors Android outgoingSigSeq & expectedSigSeq)
    private long _outgoingSigSeq = 1L;
    private long _expectedIncomingSigSeq = 1L;

    // DataChannel sequence numbers
    private long _outgoingDcSeq = 1L;
    private long _outgoingRtDcSeq = 1L;
    private long _expectedIncomingDcSeq = 1L;

    private EphemeralIceConfig? _iceConfig;
    private CancellationTokenSource? _heartbeatCts;
    private CancellationTokenSource? _disconnectGraceCts;
    private volatile bool _manualDisconnect;
    private volatile bool _disposed;
    private readonly object _dcSendLock = new();
    private readonly object _rtSendLock = new();
    private readonly SemaphoreSlim _outgoingSigSendLock = new(1, 1);
    private readonly object _sigIceLock = new();
    private bool _offerSent;
    private readonly List<string> _pendingOutgoingIce = new();
    private bool _remoteDescriptionSet;
    private readonly List<RTCIceCandidateInit> _pendingIncomingIce = new();

    // ── Events ────────────────────────────────────────────────────────────────
    public event Action? OnConnected;
    public event Action<string>? OnDisconnected;
    public event Action<string>? OnError;
    public event Action<string>? OnStatusUpdate;
    public event Action<int, int>? OnFrameResolutionChanged;

    public SessionCoordinator(
        string signalingUrl,
        string myDeviceId,
        string myAlias,
        string targetDeviceId,
        string targetPassword,
        SwapChainPanel swapChainPanel,
        string apiToken = "")
    {
        _signalingUrl = signalingUrl;
        _apiToken = apiToken;
        _myDeviceId = DeviceIdUtil.Normalize(myDeviceId);
        _myAlias = myAlias;
        _targetDeviceId = DeviceIdUtil.Normalize(targetDeviceId);
        _targetPassword = targetPassword;
        _swapChainPanel = swapChainPanel;
        _logger = App.LoggerFactory.CreateLogger<SessionCoordinator>();
    }

    // ── Public API ────────────────────────────────────────────────────────────

    public async Task StartAsync()
    {
        _signaling = new SignalingClient(_signalingUrl, _apiToken);

        _signaling.OnRegistered        += OnSignalingRegistered;
        _signaling.OnE2eeAck           += OnE2eeAck;
        _signaling.OnE2eeReject        += OnE2eeReject;
        _signaling.OnWebRtcAnswer      += OnSignalingAnswer;
        _signaling.OnWebRtcIce         += OnSignalingIceCandidate;
        _signaling.OnSessionEndedWithId += (sessionId, reason) =>
        {
            if (_disposed || _manualDisconnect) return;
            if (string.IsNullOrEmpty(sessionId) || sessionId == _sessionId)
            {
                OnDisconnected?.Invoke(reason);
            }
        };
        _signaling.OnReplaced          += reason =>
        {
            if (!_disposed && !_manualDisconnect)
            {
                OnDisconnected?.Invoke(reason);
            }
        };
        _signaling.OnDisconnected      += () =>
        {
            if (!_manualDisconnect && !_disposed)
            {
                OnDisconnected?.Invoke("Signaling terputus.");
            }
        };
        _signaling.OnError             += err => OnError?.Invoke(err);

        OnStatusUpdate?.Invoke("Menghubungkan ke signaling server…");
        await _signaling.ConnectAsync(_myDeviceId, _myAlias);
    }

    /// <summary>
    /// Kirim RemoteControlPacket (Tap, Swipe, SystemKey, Text)
    /// terenkripsi AES-256-GCM binary envelope via WebRTC DataChannel.
    /// Format wire identik dengan WebRtcRemoteManager.kt di Android.
    /// </summary>
    public async Task SendInputAsync(RemoteControlPacket packet)
    {
        if (_disposed || _manualDisconnect) return;

        try
        {
            byte[] plain = ControlPacketCodec.Encode(packet);
            if (packet is MouseMovePacket)
            {
                lock (_rtSendLock)
                {
                    if (!_disposed && !_manualDisconnect &&
                        _realtimeDataChannel?.readyState == RTCDataChannelState.open &&
                        _sessionKeys != null)
                    {
                        long rtSeq = Interlocked.Increment(ref _outgoingRtDcSeq);
                        byte[] encrypted = _crypto.EncryptEnvelope(
                            aesKey: _sessionKeys.AesSessionKey,
                            plaintext: plain,
                            sequenceNumber: rtSeq,
                            direction: E2eeCryptoEngine.DirControllerToHost
                        );
                        _realtimeDataChannel.send(encrypted);
                        return;
                    }
                }
            }
            lock (_dcSendLock)
            {
                if (_disposed || _manualDisconnect || _dataChannel?.readyState != RTCDataChannelState.open || _sessionKeys == null)
                    return;

                long seq = Interlocked.Increment(ref _outgoingDcSeq);
                byte[] encrypted = _crypto.EncryptEnvelope(
                    aesKey: _sessionKeys.AesSessionKey,
                    plaintext: plain,
                    sequenceNumber: seq,
                    direction: E2eeCryptoEngine.DirControllerToHost
                );
                _dataChannel.send(encrypted);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal mengirim input packet via DataChannel");
        }

        await Task.CompletedTask;
    }

    public async Task DisconnectAsync()
    {
        _manualDisconnect = true;
        CancelDisconnectGrace();
        _heartbeatCts?.Cancel();
        _peerConnection?.close();
        if (_signaling != null)
        {
            try
            {
                await _signaling.SendSessionEndAsync(_targetDeviceId, _sessionId, "Pengendali mengakhiri sesi.");
                await _signaling.DisconnectAsync();
            }
            catch { /* ignore cleanup errors */ }
        }
    }

    // ── Signaling Callbacks ───────────────────────────────────────────────────

    private async void OnSignalingRegistered(EphemeralIceConfig iceConfig)
    {
        _iceConfig = iceConfig;
        if (_myInit != null)
        {
            _logger.LogDebug("Kredensial ICE/TURN diperbarui via re-register.");
            return;
        }

        _logger.LogInformation("Signaling registered. Mengirim e2ee_hello ke {Target}...", _targetDeviceId);
        OnStatusUpdate?.Invoke("Terhubung ke signaling. Handshake enkripsi E2EE…");

        _myInit = _crypto.CreateEphemeralInit();
        _sessionId = Guid.NewGuid().ToString("N")[..8];

        await _signaling!.SendE2eeHelloAsync(
            targetId: _targetDeviceId,
            sessionId: _sessionId,
            pubKeyB64: _myInit.PublicKeyB64,
            nonceB64: _myInit.NonceB64,
            alias: _myAlias
        );
    }

    private async void OnE2eeAck(E2eeAckPayload ack)
    {
        if (ack.SessionId != _sessionId)
        {
            _logger.LogWarning("E2EE ack sessionId berbeda: {Ack} vs {Cur}", ack.SessionId, _sessionId);
            return;
        }
        if (_myInit == null || _iceConfig == null)
        {
            OnError?.Invoke("State error: Session init tidak valid.");
            return;
        }

        _logger.LogInformation("e2ee_ack diterima dari {Host} ({Alias})", ack.FromId, ack.HostAlias);
        OnStatusUpdate?.Invoke($"Memverifikasi kunci sesi dengan {ack.HostAlias}…");

        E2eeCryptoEngine.DerivedSessionKeys derived;
        try
        {
            derived = _crypto.DeriveSessionKeys(
                localKeyPair: _myInit.KeyPair,
                remotePublicKeyB64: ack.HostPubKeyB64,
                controllerNonceB64: _myInit.NonceB64,
                hostNonceB64: ack.HostNonceB64,
                sessionPassword: _targetPassword,
                isController: true
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Derivasi kunci ECDH gagal");
            OnError?.Invoke("Gagal melakukan pertukaran kunci ECDH.");
            return;
        }

        // Verifikasi host proof
        var expectedHostProof = _crypto.ComputeRoleProof(derived.AuthConfirmKey, "HOST", _sessionId);
        if (!_crypto.VerifyProofConstantTime(expectedHostProof, ack.HostProofB64))
        {
            _logger.LogError("Host proof tidak cocok! Kata sandi salah.");
            OnError?.Invoke("Kata sandi sesi salah atau verifikasi kunci E2EE gagal.");
            CryptoUtils.SecureWipe(derived.AesSessionKey);
            CryptoUtils.SecureWipe(derived.AuthConfirmKey);
            return;
        }

        _sessionKeys = derived;
        var clientProofB64 = _crypto.ComputeRoleProof(derived.AuthConfirmKey, "CLIENT", _sessionId);

        _logger.LogInformation("E2EE terverifikasi. Fingerprint: {FP}", derived.SafetyFingerprint);
        OnStatusUpdate?.Invoke($"🔒 E2EE OK • {derived.SafetyFingerprint[..9]}… • Membuka WebRTC…");

        await CreatePeerConnectionAndOfferAsync(_iceConfig, clientProofB64);
    }

    private void OnE2eeReject(string reason)
    {
        _logger.LogWarning("E2EE reject diterima: {Reason}", reason);
        string message = reason switch
        {
            "HOST_NOT_READY" => "Mode Host belum aktif di perangkat target.",
            "USER_DECLINED"  => "Pemilik perangkat menolak permintaan koneksi.",
            "RATE_LIMITED"   => "Terlalu banyak percobaan gagal. Tunggu 1 menit.",
            _                => $"Koneksi ditolak: {reason}"
        };
        OnError?.Invoke(message);
    }

    private void OnSignalingAnswer(WebRtcAnswerPayload answer)
    {
        var pc = _peerConnection;
        var keys = _sessionKeys;
        if (_disposed || pc == null || keys == null || answer.SessionId != _sessionId) return;
        _logger.LogInformation("WebRTC answer diterima dari {From}", answer.FromId);

        RTCSessionDescriptionInit desc;
        lock (_sigIceLock)
        {
            try
            {
                var (seq, plainJson) = _crypto.DecryptBase64ToText(
                    aesKey: keys.AesSessionKey,
                    payloadB64: answer.EncryptedSdpB64,
                    expectedDirection: E2eeCryptoEngine.DirHostToController,
                    minSequenceNumber: _expectedIncomingSigSeq
                );
                _expectedIncomingSigSeq = seq + 1L;

                var node = JsonNode.Parse(plainJson);
                var sdp = node?["sdp"]?.GetValue<string>() ?? "";
                desc = new RTCSessionDescriptionInit
                {
                    type = RTCSdpType.answer,
                    sdp = sdp
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Gagal mendekripsi SDP Answer");
                OnError?.Invoke("Gagal memproses SDP answer dari host.");
                return;
            }
        }

        try
        {
            var setResult = pc.setRemoteDescription(desc);
            if (setResult != SetDescriptionResultEnum.OK)
            {
                throw new InvalidOperationException($"setRemoteDescription gagal: {setResult}");
            }

            List<RTCIceCandidateInit> buffered;
            lock (_sigIceLock)
            {
                _remoteDescriptionSet = true;
                buffered = new List<RTCIceCandidateInit>(_pendingIncomingIce);
                _pendingIncomingIce.Clear();
            }

            foreach (var candidateInit in buffered)
            {
                if (!IceServerHelper.ShouldAcceptRemoteIceCandidate(candidateInit.candidate, out var skipReason))
                {
                    _logger.LogDebug("Skip buffered remote ICE candidate ({Reason}): {Candidate}", skipReason, candidateInit.candidate);
                    continue;
                }
                try
                {
                    pc.addIceCandidate(candidateInit);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Gagal menambahkan buffered ICE candidate");
                }
            }

            OnStatusUpdate?.Invoke("WebRTC answer terkonfigurasi. Memulai streaming…");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal memproses SDP Answer");
            OnError?.Invoke("Gagal memproses SDP answer dari host.");
        }
    }

    private void OnSignalingIceCandidate(WebRtcIcePayload ice)
    {
        var pc = _peerConnection;
        var keys = _sessionKeys;
        if (_disposed || pc == null || keys == null || ice.SessionId != _sessionId) return;

        RTCIceCandidateInit? immediateCandidate = null;
        lock (_sigIceLock)
        {
            try
            {
                var (seq, plainJson) = _crypto.DecryptBase64ToText(
                    aesKey: keys.AesSessionKey,
                    payloadB64: ice.EncryptedCandidateB64,
                    expectedDirection: E2eeCryptoEngine.DirHostToController,
                    minSequenceNumber: _expectedIncomingSigSeq
                );
                _expectedIncomingSigSeq = seq + 1L;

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

                if (_remoteDescriptionSet)
                {
                    immediateCandidate = candidateInit;
                }
                else
                {
                    _pendingIncomingIce.Add(candidateInit);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Gagal mendekripsi atau menambahkan ICE candidate");
                return;
            }
        }

        if (immediateCandidate != null)
        {
            if (!IceServerHelper.ShouldAcceptRemoteIceCandidate(immediateCandidate.candidate, out var skipReason))
            {
                _logger.LogDebug("Skip remote ICE candidate ({Reason}): {Candidate}", skipReason, immediateCandidate.candidate);
                return;
            }
            try
            {
                pc.addIceCandidate(immediateCandidate);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Gagal menambahkan ICE candidate");
            }
        }
    }

    // ── PeerConnection Setup ──────────────────────────────────────────────────

    private async Task CreatePeerConnectionAndOfferAsync(EphemeralIceConfig iceConfig, string clientProofB64)
    {
        lock (_sigIceLock)
        {
            _offerSent = false;
            _remoteDescriptionSet = false;
            _pendingOutgoingIce.Clear();
            _pendingIncomingIce.Clear();
        }

        var iceServers = await IceServerHelper.BuildSipSorceryIceServersAsync(iceConfig, _logger);
        SessionLogWriter.Append($"[Controller] ICE config prepared ({iceServers.Count} servers: {string.Join(", ", iceServers.Select(s => s.urls))})");

        _peerConnection = IceServerHelper.CreateSipSorceryPeerConnection(iceServers, _logger);
        _peerConnection.MaxReconstructedVideoFrameSize = 2 * 1024 * 1024;

        // 1. DataChannel untuk kontrol input (reliable + channel realtime unordered khusus MouseMove)
        var dcInit = new RTCDataChannelInit { ordered = true };
        _dataChannel = await _peerConnection.createDataChannel("control", dcInit);
        _realtimeDataChannel = await _peerConnection.createDataChannel("control-rt", new RTCDataChannelInit
        {
            ordered = false,
            maxRetransmits = 0
        });

        _dataChannel.onopen += () =>
        {
            _logger.LogInformation("DataChannel 'control' terbuka.");
            OnStatusUpdate?.Invoke("✅ Terhubung! Kontrol layar aktif.");
            OnConnected?.Invoke();
            StartHeartbeatLoop();
        };

        _dataChannel.onmessage += (dc, proto, data) =>
        {
            if (_sessionKeys == null) return;
            try
            {
                var (seq, plain) = _crypto.DecryptEnvelope(
                    aesKey: _sessionKeys.AesSessionKey,
                    envelope: data,
                    expectedDirection: E2eeCryptoEngine.DirHostToController,
                    minSequenceNumber: _expectedIncomingDcSeq
                );
                _expectedIncomingDcSeq = seq + 1L;

                var packet = ControlPacketCodec.Decode(plain);
                if (packet is HeartbeatPongPacket pong)
                {
                    long rtt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - pong.EchoedEpochMs;
                    _logger.LogDebug("DataChannel RTT: {Rtt}ms", rtt);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gagal memproses pesan masuk dari DataChannel");
            }
        };

        // 2. Video Track & Endpoint (RecvOnly dengan VP8 decoder)
        _renderer = new VideoFrameRenderer(_swapChainPanel);
        _renderer.OnFrameResolutionChanged += (w, h) => OnFrameResolutionChanged?.Invoke(w, h);
        _videoEndPoint = new WindowsVideoEndPoint(new VpxVideoEncoder());

        var videoTrack = new MediaStreamTrack(
            _videoEndPoint.GetVideoSinkFormats(),
            MediaStreamStatusEnum.RecvOnly
        );
        _peerConnection.addTrack(videoTrack);

        _peerConnection.OnVideoFrameReceived += _videoEndPoint.GotVideoFrame;
        _peerConnection.OnVideoFormatsNegotiated += formats =>
        {
            if (formats.Count > 0)
            {
                var first = formats[0];
                _logger.LogInformation("Video format dinegosiasikan: {Codec}", first.Codec);
                _videoEndPoint.SetVideoSinkFormat(first);
            }
        };

        _videoEndPoint.OnVideoSinkDecodedSample += (sample, width, height, stride, pixelFormat) =>
        {
            _renderer?.RenderDecodedSample(sample, (int)width, (int)height, stride, pixelFormat);
        };

        // 3. ICE Candidates -> Signaling (buffered hingga webrtc_offer terkirim agar seq & urutan tetap konsisten)
        var createdPc = _peerConnection;
        _peerConnection.onicecandidate += candidate =>
        {
            if (candidate == null || string.IsNullOrWhiteSpace(candidate.candidate)) return;
            if (_sessionKeys == null || _peerConnection != createdPc) return;

            SessionLogWriter.Append($"[Controller] Local ICE candidate: {candidate.ToShortString()}");

            var iceJson = JsonSerializer.Serialize(new
            {
                sdpMid = candidate.sdpMid ?? "",
                sdpMLineIndex = candidate.sdpMLineIndex,
                sdp = candidate.candidate
            });

            bool sendNow;
            lock (_sigIceLock)
            {
                if (_offerSent)
                {
                    sendNow = true;
                }
                else
                {
                    _pendingOutgoingIce.Add(iceJson);
                    sendNow = false;
                }
            }

            if (sendNow)
            {
                _ = SendLocalIceCandidateSerializedAsync(createdPc, iceJson);
            }
        };

        // 4. Connection State Tracking
        _peerConnection.oniceconnectionstatechange += iceState =>
        {
            if (_peerConnection != createdPc || _disposed || _manualDisconnect) return;
            _logger.LogInformation("Controller ICE connection state: {IceState}", iceState);
            SessionLogWriter.Append($"[Controller] ICE connection state={iceState}");
        };

        _peerConnection.onconnectionstatechange += state =>
        {
            if (_peerConnection != createdPc || _disposed || _manualDisconnect) return;
            _logger.LogInformation("PeerConnection state: {State}", state);
            SessionLogWriter.Append($"[Controller] PeerConnection state={state}");
            if (state == RTCPeerConnectionState.connected)
            {
                CancelDisconnectGrace();
                OnStatusUpdate?.Invoke("WebRTC P2P tersambung!");
            }
            else if (state == RTCPeerConnectionState.disconnected)
            {
                OnStatusUpdate?.Invoke("🟡 Koneksi tidak stabil • Menunggu pemulihan…");
                ScheduleDisconnectGrace(createdPc);
            }
            else if (state == RTCPeerConnectionState.failed ||
                     state == RTCPeerConnectionState.closed)
            {
                CancelDisconnectGrace();
                OnDisconnected?.Invoke($"Koneksi WebRTC {state}");
            }
        };

        // 5. Buat Offer
        var offer = _peerConnection.createOffer();
        await _peerConnection.setLocalDescription(offer);

        var sdpJson = JsonSerializer.Serialize(new
        {
            sdpType = "offer",
            sdp = offer.sdp
        });

        await _outgoingSigSendLock.WaitAsync();
        try
        {
            if (_peerConnection != createdPc || _sessionKeys == null || _signaling == null) return;

            long offerSeq = Interlocked.Increment(ref _outgoingSigSeq);
            var encryptedSdp = _crypto.EncryptTextToBase64(
                aesKey: _sessionKeys.AesSessionKey,
                text: sdpJson,
                sequenceNumber: offerSeq,
                direction: E2eeCryptoEngine.DirControllerToHost
            );

            await _signaling.SendEncryptedOfferAsync(_targetDeviceId, _sessionId, encryptedSdp, clientProofB64);
        }
        finally
        {
            _outgoingSigSendLock.Release();
        }

        List<string> queuedOutgoingIce;
        lock (_sigIceLock)
        {
            _offerSent = true;
            queuedOutgoingIce = new List<string>(_pendingOutgoingIce);
            _pendingOutgoingIce.Clear();
        }

        foreach (var iceJson in queuedOutgoingIce)
        {
            await SendLocalIceCandidateSerializedAsync(createdPc, iceJson);
        }

        _logger.LogInformation("Offer terenkripsi berhasil dikirim ke {Target}", _targetDeviceId);
        OnStatusUpdate?.Invoke("WebRTC offer dikirim. Menunggu respons host…");
    }

    private async Task SendLocalIceCandidateSerializedAsync(RTCPeerConnection expectedPc, string iceJson)
    {
        await _outgoingSigSendLock.WaitAsync();
        try
        {
            if (_peerConnection != expectedPc || _sessionKeys == null || _signaling == null) return;

            long seq = Interlocked.Increment(ref _outgoingSigSeq);
            var encrypted = _crypto.EncryptTextToBase64(
                aesKey: _sessionKeys.AesSessionKey,
                text: iceJson,
                sequenceNumber: seq,
                direction: E2eeCryptoEngine.DirControllerToHost
            );
            await _signaling.SendEncryptedIceCandidateAsync(_targetDeviceId, encrypted, _sessionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal mengenkripsi dan mengirim ICE candidate");
        }
        finally
        {
            _outgoingSigSendLock.Release();
        }
    }

    private void StartHeartbeatLoop()
    {
        _heartbeatCts?.Cancel();
        _heartbeatCts = new CancellationTokenSource();
        var token = _heartbeatCts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(2500, token);
                if (_dataChannel?.readyState == RTCDataChannelState.open)
                {
                    await SendInputAsync(RemoteControlPacket.Ping());
                }
            }
        }, token);
    }

    private void ScheduleDisconnectGrace(RTCPeerConnection expectedPc)
    {
        var nextCts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _disconnectGraceCts, nextCts);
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
                if (token.IsCancellationRequested || _disposed || _manualDisconnect) return;
                if (_peerConnection == expectedPc &&
                    expectedPc.connectionState != RTCPeerConnectionState.connected)
                {
                    OnDisconnected?.Invoke("Koneksi WebRTC terputus (timeout pemulihan 12 detik)");
                }
            }
            catch (OperationCanceledException) { /* recovered or closed */ }
        }, token);
    }

    private void CancelDisconnectGrace()
    {
        var cts = Interlocked.Exchange(ref _disconnectGraceCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            try { cts.Dispose(); } catch { /* ignore */ }
        }
    }

    // ── Dispose ───────────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _manualDisconnect = true;
        CancelDisconnectGrace();
        await DisconnectAsync();
        _peerConnection?.Dispose();
        _renderer?.Dispose();
        _videoEndPoint?.Dispose();
        _myInit?.KeyPair?.Dispose();

        if (_sessionKeys != null)
        {
            CryptoUtils.SecureWipe(_sessionKeys.AesSessionKey);
            CryptoUtils.SecureWipe(_sessionKeys.AuthConfirmKey);
        }

        if (_signaling != null)
            await _signaling.DisposeAsync();
    }
}
