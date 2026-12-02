package com.agoy507.mdremote.webrtc

import android.content.Context
import android.content.Intent
import com.agoy507.mdremote.crypto.E2eeCryptoEngine
import com.agoy507.mdremote.model.ConnectionTelemetry
import com.agoy507.mdremote.model.ControlPacketCodec
import com.agoy507.mdremote.model.RemoteControlPacket
import com.agoy507.mdremote.model.RemoteRouteType
import com.agoy507.mdremote.model.StreamQualityPreset
import com.agoy507.mdremote.platform.HostCaptureHandle
import com.agoy507.mdremote.platform.HostPlatformBridge
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import org.webrtc.DataChannel
import org.webrtc.DefaultVideoDecoderFactory
import org.webrtc.DefaultVideoEncoderFactory
import org.webrtc.EglBase
import org.webrtc.IceCandidate
import org.webrtc.MediaConstraints
import org.webrtc.MediaStream
import org.webrtc.MediaStreamTrack
import org.webrtc.PeerConnection
import org.webrtc.PeerConnectionFactory
import org.webrtc.RTCStatsReport
import org.webrtc.RtpTransceiver
import org.webrtc.SdpObserver
import org.webrtc.SessionDescription
import org.webrtc.VideoSink
import org.webrtc.VideoTrack
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicLong
import javax.crypto.SecretKey

class WebRtcRemoteManager(
    private val context: Context,
    private val scope: CoroutineScope,
    private val cryptoEngine: E2eeCryptoEngine,
) {
    interface Callbacks {
        fun onLocalSdpCreated(sdp: SessionDescription)
        fun onLocalIceCandidate(candidate: IceCandidate)
        fun onPeerConnectionStateChanged(state: PeerConnection.PeerConnectionState)
        fun onControlChannelOpen() = Unit
        fun onControlPacketReceived(packet: RemoteControlPacket)
        fun onScreenCaptureStopped()
        fun onError(message: String)
    }

    val eglBase: EglBase by lazy { EglBase.create() }
    private var factory: PeerConnectionFactory? = null
    private var peerConnection: PeerConnection? = null
    private var dataChannel: DataChannel? = null
    private var realtimeDataChannel: DataChannel? = null
    private var hostCaptureHandle: HostCaptureHandle? = null
    private var remoteVideoTrack: VideoTrack? = null
    private var attachedRenderer: VideoSink? = null

    private var aesKey: SecretKey? = null
    private var isControllerRole: Boolean = false
    private var controllerPreset: StreamQualityPreset = StreamQualityPreset.SHARP_HD
    private var callbacks: Callbacks? = null
    private var statsJob: Job? = null
    private var lastBytesCount: Long = 0L
    private var lastBytesTimestampMs: Long = 0L

    private val outgoingSeq = AtomicLong(1L)
    private val expectedIncomingSeq = AtomicLong(1L)
    private val outgoingRtSeq = AtomicLong(1L)
    private val expectedIncomingRtSeq = AtomicLong(1L)

    private val iceQueueLock = Any()
    private val dcSendLock = Any()
    private val rtSendLock = Any()
    private var remoteDescriptionSet = false
    private val pendingRemoteIceCandidates = mutableListOf<IceCandidate>()
    private var localSdpDispatched = false
    private val pendingLocalIceCandidates = mutableListOf<IceCandidate>()

    private val _telemetry = MutableStateFlow(ConnectionTelemetry())
    val telemetry: StateFlow<ConnectionTelemetry> = _telemetry.asStateFlow()

    @Synchronized
    private fun ensureFactory(): PeerConnectionFactory {
        factory?.let { return it }
        PeerConnectionFactory.initialize(
            PeerConnectionFactory.InitializationOptions.builder(context.applicationContext)
                .setEnableInternalTracer(false)
                .createInitializationOptions(),
        )
        val created = PeerConnectionFactory.builder()
            .setVideoEncoderFactory(DefaultVideoEncoderFactory(eglBase.eglBaseContext, true, true))
            .setVideoDecoderFactory(DefaultVideoDecoderFactory(eglBase.eglBaseContext))
            .createPeerConnectionFactory()
        factory = created
        return created
    }

    fun startSession(
        iceServers: List<PeerConnection.IceServer>,
        aesSessionKey: SecretKey,
        safetyFingerprint: String,
        isController: Boolean,
        mediaProjectionIntent: Intent?,
        qualityPreset: StreamQualityPreset,
        sessionCallbacks: Callbacks,
    ) {
        stopSession()
        this.callbacks = sessionCallbacks
        this.aesKey = aesSessionKey
        this.isControllerRole = isController
        this.controllerPreset = qualityPreset
        outgoingSeq.set(1L)
        expectedIncomingSeq.set(1L)
        outgoingRtSeq.set(1L)
        expectedIncomingRtSeq.set(1L)
        synchronized(iceQueueLock) {
            remoteDescriptionSet = false
            pendingRemoteIceCandidates.clear()
            localSdpDispatched = false
            pendingLocalIceCandidates.clear()
        }
        lastBytesCount = 0L
        lastBytesTimestampMs = System.currentTimeMillis()
        _telemetry.value = ConnectionTelemetry(
            e2eeVerified = true,
            safetyFingerprint = safetyFingerprint,
            routeType = RemoteRouteType.NEGOTIATING,
        )

        val pcFactory = ensureFactory()
        val rtcConfig = PeerConnection.RTCConfiguration(iceServers).apply {
            sdpSemantics = PeerConnection.SdpSemantics.UNIFIED_PLAN
            continualGatheringPolicy = PeerConnection.ContinualGatheringPolicy.GATHER_CONTINUALLY
            bundlePolicy = PeerConnection.BundlePolicy.MAXBUNDLE
        }

        val pc = pcFactory.createPeerConnection(
            rtcConfig,
            object : PeerConnection.Observer {
                override fun onSignalingChange(newState: PeerConnection.SignalingState?) = Unit
                override fun onIceConnectionChange(newState: PeerConnection.IceConnectionState?) = Unit
                override fun onIceConnectionReceivingChange(receiving: Boolean) = Unit
                override fun onIceGatheringChange(newState: PeerConnection.IceGatheringState?) = Unit

                override fun onIceCandidate(candidate: IceCandidate) {
                    val dispatchNow = synchronized(iceQueueLock) {
                        if (localSdpDispatched) {
                            true
                        } else {
                            pendingLocalIceCandidates.add(candidate)
                            false
                        }
                    }
                    if (dispatchNow) {
                        callbacks?.onLocalIceCandidate(candidate)
                    }
                }

                override fun onIceCandidatesRemoved(candidates: Array<out IceCandidate>?) = Unit
                override fun onAddStream(stream: MediaStream?) = Unit
                override fun onRemoveStream(stream: MediaStream?) = Unit

                override fun onDataChannel(channel: DataChannel) {
                    bindDataChannel(channel)
                }

                override fun onRenegotiationNeeded() = Unit

                override fun onTrack(transceiver: RtpTransceiver?) {
                    val track = transceiver?.receiver?.track()
                    if (track is VideoTrack) {
                        remoteVideoTrack = track
                        track.setEnabled(true)
                        attachedRenderer?.let { renderer ->
                            track.addSink(renderer)
                        }
                    }
                }

                override fun onConnectionChange(newState: PeerConnection.PeerConnectionState) {
                    if (newState == PeerConnection.PeerConnectionState.CONNECTED && !isControllerRole) {
                        hostCaptureHandle?.reapplyBitrateLimit()
                    }
                    callbacks?.onPeerConnectionStateChanged(newState)
                }
            },
        ) ?: run {
            callbacks?.onError("Gagal menginisialisasi PeerConnection WebRTC.")
            return
        }

        peerConnection = pc

        if (isController) {
            pc.addTransceiver(
                MediaStreamTrack.MediaType.MEDIA_TYPE_VIDEO,
                RtpTransceiver.RtpTransceiverInit(RtpTransceiver.RtpTransceiverDirection.RECV_ONLY),
            )
            val dc = pc.createDataChannel(
                "kendali-e2ee-ctrl",
                DataChannel.Init().apply { ordered = true },
            )
            bindDataChannel(dc)
            val rtDc = pc.createDataChannel(
                "kendali-e2ee-rt",
                DataChannel.Init().apply {
                    ordered = false
                    maxRetransmits = 0
                },
            )
            bindDataChannel(rtDc)
        } else {
            if (mediaProjectionIntent == null) {
                callbacks?.onError("Izin MediaProjection tidak tersedia untuk mode Host.")
                return
            }
            hostCaptureHandle = HostPlatformBridge.startHostScreenCapture(
                context = context,
                eglBase = eglBase,
                pcFactory = pcFactory,
                pc = pc,
                projectionIntent = mediaProjectionIntent,
                preset = qualityPreset,
                onCaptureStopped = { callbacks?.onScreenCaptureStopped() },
                onError = { message -> callbacks?.onError(message) },
            )
        }

        startTelemetryLoop()
    }

    fun updateQualityPreset(preset: StreamQualityPreset) {
        if (!isControllerRole) {
            hostCaptureHandle?.updateQualityPreset(preset)
        } else {
            controllerPreset = preset
            sendControlPacket(RemoteControlPacket.QualityChange(preset))
        }
    }

    fun createOffer() {
        val pc = peerConnection ?: return
        val constraints = MediaConstraints().apply {
            mandatory.add(MediaConstraints.KeyValuePair("OfferToReceiveVideo", if (isControllerRole) "true" else "false"))
            mandatory.add(MediaConstraints.KeyValuePair("OfferToReceiveAudio", "false"))
        }
        pc.createOffer(
            object : SimpleSdpObserver("createOffer") {
                override fun onCreateSuccess(sdp: SessionDescription) {
                    val tunedOffer = if (isControllerRole) {
                        val preset = controllerPreset
                        val tunedDesc = SdpBitrateTuner.injectVideoBitrateHints(
                            sdp = sdp.description,
                            startKbps = SdpBitrateTuner.startBitrateKbpsFor(preset),
                            minKbps = SdpBitrateTuner.minBitrateKbpsFor(preset),
                            maxKbps = preset.maxBitrateKbps,
                        )
                        SessionDescription(sdp.type, tunedDesc)
                    } else {
                        sdp
                    }
                    pc.setLocalDescription(SimpleSdpObserver("setLocalOffer"), tunedOffer)
                    dispatchLocalSdpAndFlushIce(tunedOffer)
                }
            },
            constraints,
        )
    }

    fun setRemoteDescriptionAndMaybeAnswer(sdp: SessionDescription) {
        val pc = peerConnection ?: return
        pc.setRemoteDescription(
            object : SimpleSdpObserver("setRemoteDescription") {
                override fun onSetSuccess() {
                    val bufferedRemote = synchronized(iceQueueLock) {
                        remoteDescriptionSet = true
                        pendingRemoteIceCandidates.toList().also { pendingRemoteIceCandidates.clear() }
                    }
                    for (candidate in bufferedRemote) {
                        pc.addIceCandidate(candidate)
                    }

                    if (sdp.type == SessionDescription.Type.OFFER) {
                        val constraints = MediaConstraints().apply {
                            mandatory.add(MediaConstraints.KeyValuePair("OfferToReceiveVideo", "false"))
                            mandatory.add(MediaConstraints.KeyValuePair("OfferToReceiveAudio", "false"))
                        }
                        pc.createAnswer(
                            object : SimpleSdpObserver("createAnswer") {
                                override fun onCreateSuccess(sdp: SessionDescription) {
                                    val tunedAnswer = if (!isControllerRole) {
                                        val preset = hostCaptureHandle?.currentPreset()
                                            ?: StreamQualityPreset.SHARP_HD
                                        val tunedDesc = SdpBitrateTuner.injectVideoBitrateHints(
                                            sdp = sdp.description,
                                            startKbps = SdpBitrateTuner.startBitrateKbpsFor(preset),
                                            minKbps = SdpBitrateTuner.minBitrateKbpsFor(preset),
                                            maxKbps = preset.maxBitrateKbps,
                                        )
                                        SessionDescription(sdp.type, tunedDesc)
                                    } else {
                                        sdp
                                    }
                                    pc.setLocalDescription(
                                        object : SimpleSdpObserver("setLocalAnswer") {
                                            override fun onSetSuccess() {
                                                if (!isControllerRole) {
                                                    hostCaptureHandle?.reapplyBitrateLimit()
                                                }
                                            }
                                        },
                                        tunedAnswer,
                                    )
                                    dispatchLocalSdpAndFlushIce(tunedAnswer)
                                }
                            },
                            constraints,
                        )
                    }
                }
            },
            sdp,
        )
    }

    private fun dispatchLocalSdpAndFlushIce(sdp: SessionDescription) {
        val cb = callbacks ?: return
        cb.onLocalSdpCreated(sdp)
        val bufferedLocal = synchronized(iceQueueLock) {
            localSdpDispatched = true
            pendingLocalIceCandidates.toList().also { pendingLocalIceCandidates.clear() }
        }
        for (candidate in bufferedLocal) {
            cb.onLocalIceCandidate(candidate)
        }
    }

    fun addRemoteIceCandidate(candidate: IceCandidate) {
        val pc = peerConnection ?: return
        val canAddNow = synchronized(iceQueueLock) {
            if (remoteDescriptionSet) {
                true
            } else {
                pendingRemoteIceCandidates.add(candidate)
                false
            }
        }
        if (canAddNow) {
            pc.addIceCandidate(candidate)
        }
    }

    fun attachVideoRenderer(sink: VideoSink) {
        attachedRenderer = sink
        remoteVideoTrack?.addSink(sink)
    }

    fun detachVideoRenderer(sink: VideoSink) {
        if (attachedRenderer === sink) {
            remoteVideoTrack?.removeSink(sink)
            attachedRenderer = null
        }
    }

    fun sendControlPacket(packet: RemoteControlPacket): Boolean {
        val direction = if (isControllerRole) {
            E2eeCryptoEngine.DIR_CONTROLLER_TO_HOST
        } else {
            E2eeCryptoEngine.DIR_HOST_TO_CONTROLLER
        }
        val plain = ControlPacketCodec.encode(packet)
        if (packet is RemoteControlPacket.MouseMove) {
            synchronized(rtSendLock) {
                val rtDc = realtimeDataChannel
                val key = aesKey
                if (rtDc != null && rtDc.state() == DataChannel.State.OPEN && key != null) {
                    val encrypted = cryptoEngine.encryptEnvelope(
                        aesKey = key,
                        plaintext = plain,
                        sequenceNumber = outgoingRtSeq.getAndIncrement(),
                        direction = direction,
                    )
                    return rtDc.send(DataChannel.Buffer(ByteBuffer.wrap(encrypted), true))
                }
            }
        }
        synchronized(dcSendLock) {
            val dc = dataChannel ?: return false
            if (dc.state() != DataChannel.State.OPEN) return false
            val key = aesKey ?: return false
            val encrypted = cryptoEngine.encryptEnvelope(
                aesKey = key,
                plaintext = plain,
                sequenceNumber = outgoingSeq.getAndIncrement(),
                direction = direction,
            )
            return dc.send(DataChannel.Buffer(ByteBuffer.wrap(encrypted), true))
        }
    }

    fun updateMeasuredRtt(rttMs: Int) {
        _telemetry.value = _telemetry.value.copy(rttMs = rttMs.coerceAtLeast(1))
    }

    private fun bindDataChannel(channel: DataChannel) {
        val isRealtime = channel.label().endsWith("-rt", ignoreCase = true)
        if (isRealtime) {
            realtimeDataChannel = channel
        } else {
            dataChannel = channel
        }
        val incomingSeqCounter = if (isRealtime) expectedIncomingRtSeq else expectedIncomingSeq
        channel.registerObserver(
            object : DataChannel.Observer {
                override fun onBufferedAmountChange(previousAmount: Long) = Unit
                override fun onStateChange() {
                    if (!isRealtime && channel.state() == DataChannel.State.OPEN) {
                        callbacks?.onControlChannelOpen()
                    }
                }

                override fun onMessage(buffer: DataChannel.Buffer) {
                    val key = aesKey ?: return
                    val bytes = ByteArray(buffer.data.remaining())
                    buffer.data.get(bytes)
                    val expectedDir = if (isControllerRole) {
                        E2eeCryptoEngine.DIR_HOST_TO_CONTROLLER
                    } else {
                        E2eeCryptoEngine.DIR_CONTROLLER_TO_HOST
                    }
                    runCatching {
                        val (seq, plain) = cryptoEngine.decryptEnvelope(
                            aesKey = key,
                            envelope = bytes,
                            expectedDirection = expectedDir,
                            minSequenceNumber = incomingSeqCounter.get(),
                        )
                        incomingSeqCounter.set(seq + 1L)
                        val packet = ControlPacketCodec.decode(plain)
                        callbacks?.onControlPacketReceived(packet)
                    }
                }
            },
        )
    }

    private fun startTelemetryLoop() {
        statsJob?.cancel()
        statsJob = scope.launch {
            while (isActive) {
                delay(1_200L)
                val pc = peerConnection ?: continue
                pc.getStats { report ->
                    parseStatsReport(report)
                }
            }
        }
    }

    private fun parseStatsReport(report: RTCStatsReport) {
        var rttMs = _telemetry.value.rttMs
        var fps = _telemetry.value.fps
        var bitrateKbps = _telemetry.value.bitrateKbps
        var routeType = _telemetry.value.routeType
        var bytesNow = 0L

        val statsMap = report.statsMap
        for (stat in statsMap.values) {
            when (stat.type) {
                "candidate-pair" -> {
                    val state = stat.members["state"] as? String
                    val nominated = stat.members["nominated"] as? Boolean ?: false
                    if (state == "succeeded" || nominated) {
                        val rttSec = (stat.members["currentRoundTripTime"] as? Number)?.toDouble()
                        if (rttSec != null && rttSec > 0.0) {
                            rttMs = (rttSec * 1000.0).toInt().coerceAtLeast(1)
                        }
                        val localCandId = stat.members["localCandidateId"] as? String
                        val localCand = localCandId?.let { statsMap[it] }
                        val candType = localCand?.members?.get("candidateType") as? String
                        routeType = if (candType == "relay") {
                            RemoteRouteType.TURN_RELAY
                        } else {
                            RemoteRouteType.DIRECT_P2P
                        }
                    }
                }
                "inbound-rtp", "outbound-rtp" -> {
                    val kind = stat.members["kind"] as? String ?: stat.members["mediaType"] as? String
                    if (kind == "video") {
                        val framesPerSec = (stat.members["framesPerSecond"] as? Number)?.toInt()
                        if (framesPerSec != null && framesPerSec >= 0) {
                            fps = framesPerSec
                        }
                        val b = (stat.members["bytesReceived"] as? Number)?.toLong()
                            ?: (stat.members["bytesSent"] as? Number)?.toLong()
                        if (b != null) bytesNow += b
                    }
                }
            }
        }

        val now = System.currentTimeMillis()
        val elapsedMs = (now - lastBytesTimestampMs).coerceAtLeast(1L)
        if (bytesNow > 0L && lastBytesCount > 0L && bytesNow >= lastBytesCount) {
            val deltaBytes = bytesNow - lastBytesCount
            bitrateKbps = ((deltaBytes * 8L) / elapsedMs).toInt()
        }
        if (bytesNow > 0L) {
            lastBytesCount = bytesNow
            lastBytesTimestampMs = now
        }

        _telemetry.value = _telemetry.value.copy(
            rttMs = rttMs,
            fps = fps,
            bitrateKbps = bitrateKbps,
            routeType = routeType,
        )
    }

    fun stopSession() {
        synchronized(iceQueueLock) {
            remoteDescriptionSet = false
            pendingRemoteIceCandidates.clear()
            localSdpDispatched = false
            pendingLocalIceCandidates.clear()
        }
        hostCaptureHandle?.stopAndDispose()
        hostCaptureHandle = null
        HostPlatformBridge.clearCaptureDimensions()

        statsJob?.cancel()
        statsJob = null

        runCatching { dataChannel?.unregisterObserver() }
        runCatching { dataChannel?.close() }
        dataChannel = null

        runCatching { realtimeDataChannel?.unregisterObserver() }
        runCatching { realtimeDataChannel?.close() }
        realtimeDataChannel = null

        attachedRenderer?.let { renderer ->
            runCatching { remoteVideoTrack?.removeSink(renderer) }
        }
        remoteVideoTrack = null

        runCatching { peerConnection?.close() }
        runCatching { peerConnection?.dispose() }
        peerConnection = null
        aesKey = null
        callbacks = null
    }

    private open class SimpleSdpObserver(private val tag: String) : SdpObserver {
        override fun onCreateSuccess(sdp: SessionDescription) = Unit
        override fun onSetSuccess() = Unit
        override fun onCreateFailure(error: String?) = Unit
        override fun onSetFailure(error: String?) = Unit
    }
}
