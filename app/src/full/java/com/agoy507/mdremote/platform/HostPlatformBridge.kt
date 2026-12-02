package com.agoy507.mdremote.platform

import android.content.Context
import android.content.Intent
import android.hardware.display.DisplayManager
import android.media.projection.MediaProjection
import android.os.Handler
import android.os.Looper
import android.view.Display
import androidx.compose.material3.SnackbarHostState
import androidx.compose.runtime.Composable
import com.agoy507.mdremote.model.DeviceIdentity
import com.agoy507.mdremote.model.HostStatus
import com.agoy507.mdremote.model.IncomingConnectionRequest
import com.agoy507.mdremote.model.RemoteSystemAction
import com.agoy507.mdremote.model.SignalingStatus
import com.agoy507.mdremote.model.StreamQualityPreset
import com.agoy507.mdremote.model.TrustedDeviceEntry
import com.agoy507.mdremote.service.AccessibilityBridge
import com.agoy507.mdremote.service.HostDisplayHelper
import com.agoy507.mdremote.service.RemoteHostService
import com.agoy507.mdremote.service.RemoteStandbyService
import com.agoy507.mdremote.ui.components.IncomingApprovalDialog
import com.agoy507.mdremote.ui.screens.BerandaScreen
import com.agoy507.mdremote.webrtc.SdpBitrateTuner
import kotlinx.coroutines.flow.StateFlow
import org.webrtc.EglBase
import org.webrtc.PeerConnection
import org.webrtc.PeerConnectionFactory
import org.webrtc.RtpParameters
import org.webrtc.RtpSender
import org.webrtc.ScreenCapturerAndroid
import org.webrtc.SurfaceTextureHelper
import org.webrtc.VideoCapturer
import org.webrtc.VideoSource
import org.webrtc.VideoTrack

object HostPlatformBridge {
    const val IS_CONTROLLER_ONLY: Boolean = false

    val isAccessibilityConnected: StateFlow<Boolean>
        get() = AccessibilityBridge.isConnected

    fun isAccessibilityEnabledInSettings(context: Context): Boolean =
        AccessibilityBridge.isAccessibilityEnabledInSettings(context)

    fun startStandbyService(context: Context) = RemoteStandbyService.start(context)

    fun updateStandbyStatus(context: Context, statusText: String) =
        RemoteStandbyService.updateStatus(context, statusText)

    fun startHostService(context: Context, projectionData: Intent) =
        RemoteHostService.start(context, projectionData)

    fun updateHostNotification(context: Context, statusText: String) =
        RemoteHostService.updateStatus(context, statusText)

    fun stopHostService(context: Context) = RemoteHostService.stop(context)

    fun clearCaptureDimensions() = AccessibilityBridge.updateCaptureDimensions(0, 0)

    fun dispatchTap(xNorm: Float, yNorm: Float, isLongPress: Boolean) =
        AccessibilityBridge.dispatchTap(xNorm, yNorm, isLongPress)

    fun dispatchSwipe(startX: Float, startY: Float, endX: Float, endY: Float, durationMs: Long) =
        AccessibilityBridge.dispatchSwipe(startX, startY, endX, endY, durationMs)

    fun dispatchBackspace() = AccessibilityBridge.dispatchBackspace()

    fun dispatchTextInput(text: String) = AccessibilityBridge.dispatchTextInput(text)

    fun dispatchSystemAction(action: RemoteSystemAction) = AccessibilityBridge.dispatchSystemAction(action)

    fun startHostScreenCapture(
        context: Context,
        eglBase: EglBase,
        pcFactory: PeerConnectionFactory,
        pc: PeerConnection,
        projectionIntent: Intent,
        preset: StreamQualityPreset,
        onCaptureStopped: () -> Unit,
        onError: (String) -> Unit,
    ): HostCaptureHandle? {
        return FullHostCaptureSession(
            context = context,
            eglBase = eglBase,
            pcFactory = pcFactory,
            pc = pc,
            projectionIntent = projectionIntent,
            initialPreset = preset,
            onCaptureStopped = onCaptureStopped,
        ).let { session ->
            if (session.start(onError)) session else null
        }
    }

    @Composable
    fun RenderHostTab(
        identity: DeviceIdentity,
        signalingStatus: SignalingStatus,
        hostStatus: HostStatus,
        accessibilityEnabled: Boolean,
        requireVisualApproval: Boolean,
        allowTouchControl: Boolean,
        trustedControllers: List<TrustedDeviceEntry>,
        snackbarHostState: SnackbarHostState,
        onRefreshPermissions: () -> Unit,
        onNavigateToServer: () -> Unit,
        onRegeneratePassword: () -> Unit,
        onUpdateCustomPassword: (String) -> Unit,
        onToggleVisualApproval: (Boolean) -> Unit,
        onToggleAllowTouchControl: (Boolean) -> Unit,
        onRemoveTrustedController: (String) -> Unit,
        onStartHostWithProjection: (Intent) -> Unit,
        onStopHost: () -> Unit,
    ) {
        BerandaScreen(
            identity = identity,
            signalingStatus = signalingStatus,
            hostStatus = hostStatus,
            accessibilityEnabled = accessibilityEnabled,
            requireVisualApproval = requireVisualApproval,
            allowTouchControl = allowTouchControl,
            trustedControllers = trustedControllers,
            snackbarHostState = snackbarHostState,
            onRefreshPermissions = onRefreshPermissions,
            onNavigateToServer = onNavigateToServer,
            onRegeneratePassword = onRegeneratePassword,
            onUpdateCustomPassword = onUpdateCustomPassword,
            onToggleVisualApproval = onToggleVisualApproval,
            onToggleAllowTouchControl = onToggleAllowTouchControl,
            onRemoveTrustedController = onRemoveTrustedController,
            onStartHostWithProjection = onStartHostWithProjection,
            onStopHost = onStopHost,
        )
    }

    @Composable
    fun RenderIncomingApprovalDialog(
        request: IncomingConnectionRequest,
        onApprove: () -> Unit,
        onReject: () -> Unit,
    ) {
        IncomingApprovalDialog(
            request = request,
            onApprove = onApprove,
            onReject = onReject,
        )
    }

    private class FullHostCaptureSession(
        private val context: Context,
        private val eglBase: EglBase,
        private val pcFactory: PeerConnectionFactory,
        private val pc: PeerConnection,
        private val projectionIntent: Intent,
        initialPreset: StreamQualityPreset,
        private val onCaptureStopped: () -> Unit,
    ) : HostCaptureHandle {
        private var currentHostPreset: StreamQualityPreset = initialPreset
        private var videoCapturer: VideoCapturer? = null
        private var videoSource: VideoSource? = null
        private var localVideoTrack: VideoTrack? = null
        private var localVideoSender: RtpSender? = null
        private var surfaceTextureHelper: SurfaceTextureHelper? = null
        @Volatile private var activeCaptureWidth: Int = 0
        @Volatile private var activeCaptureHeight: Int = 0
        private var displayListener: DisplayManager.DisplayListener? = null

        fun start(onError: (String) -> Unit): Boolean {
            val capturer = ScreenCapturerAndroid(
                projectionIntent,
                object : MediaProjection.Callback() {
                    override fun onStop() {
                        onCaptureStopped()
                    }

                    override fun onCapturedContentResize(width: Int, height: Int) {
                        syncCaptureDimensionsForDisplayChange()
                    }
                },
            )
            videoCapturer = capturer
            val helper = SurfaceTextureHelper.create("KendaliScreenCapture", eglBase.eglBaseContext)
            surfaceTextureHelper = helper
            val source = pcFactory.createVideoSource(true)
            videoSource = source
            capturer.initialize(helper, context.applicationContext, source.capturerObserver)
            val (capW, capH) = calculateCaptureDimensions(currentHostPreset)
            runCatching {
                capturer.startCapture(capW, capH, currentHostPreset.fps)
            }.onFailure { err ->
                stopAndDispose()
                onError("Gagal memulai tangkapan layar: ${err.message}")
                return false
            }
            activeCaptureWidth = capW
            activeCaptureHeight = capH
            AccessibilityBridge.updateCaptureDimensions(capW, capH)
            registerHostDisplayListener()

            val track = pcFactory.createVideoTrack("KENDALI_SCREEN_V0", source)
            track.setEnabled(true)
            localVideoTrack = track
            localVideoSender = pc.addTrack(track, listOf("kendali-stream"))
            applyBitrateLimit(currentHostPreset)
            return true
        }

        override fun currentPreset(): StreamQualityPreset = currentHostPreset

        override fun updateQualityPreset(preset: StreamQualityPreset) {
            currentHostPreset = preset
            val (capW, capH) = calculateCaptureDimensions(preset)
            activeCaptureWidth = capW
            activeCaptureHeight = capH
            AccessibilityBridge.updateCaptureDimensions(capW, capH)
            runCatching {
                videoCapturer?.changeCaptureFormat(capW, capH, preset.fps)
            }
            applyBitrateLimit(preset)
        }

        override fun reapplyBitrateLimit() {
            applyBitrateLimit(currentHostPreset)
        }

        override fun stopAndDispose() {
            unregisterHostDisplayListener()
            activeCaptureWidth = 0
            activeCaptureHeight = 0
            AccessibilityBridge.updateCaptureDimensions(0, 0)

            runCatching { videoCapturer?.stopCapture() }
            runCatching { videoCapturer?.dispose() }
            videoCapturer = null

            runCatching { localVideoTrack?.dispose() }
            localVideoTrack = null
            localVideoSender = null

            runCatching { videoSource?.dispose() }
            videoSource = null

            runCatching { surfaceTextureHelper?.dispose() }
            surfaceTextureHelper = null
        }

        private fun calculateCaptureDimensions(preset: StreamQualityPreset): Pair<Int, Int> {
            val (realW, realH) = HostDisplayHelper.getRealDisplayDimensions(context)
            return HostDisplayHelper.computeCaptureDimensionsForPreset(realW, realH, preset)
        }

        private fun registerHostDisplayListener() {
            unregisterHostDisplayListener()
            val dm = context.getSystemService(Context.DISPLAY_SERVICE) as? DisplayManager ?: return
            val listener = object : DisplayManager.DisplayListener {
                override fun onDisplayAdded(displayId: Int) = Unit
                override fun onDisplayRemoved(displayId: Int) = Unit
                override fun onDisplayChanged(displayId: Int) {
                    if (displayId == Display.DEFAULT_DISPLAY) {
                        syncCaptureDimensionsForDisplayChange()
                    }
                }
            }
            displayListener = listener
            dm.registerDisplayListener(listener, Handler(Looper.getMainLooper()))
        }

        private fun unregisterHostDisplayListener() {
            val listener = displayListener ?: return
            val dm = context.getSystemService(Context.DISPLAY_SERVICE) as? DisplayManager
            runCatching { dm?.unregisterDisplayListener(listener) }
            displayListener = null
        }

        private fun syncCaptureDimensionsForDisplayChange() {
            if (videoCapturer == null) return
            val (newW, newH) = calculateCaptureDimensions(currentHostPreset)
            if (newW != activeCaptureWidth || newH != activeCaptureHeight) {
                activeCaptureWidth = newW
                activeCaptureHeight = newH
                AccessibilityBridge.updateCaptureDimensions(newW, newH)
                runCatching {
                    videoCapturer?.changeCaptureFormat(newW, newH, currentHostPreset.fps)
                }
            }
        }

        private fun applyBitrateLimit(preset: StreamQualityPreset) {
            val sender = localVideoSender ?: return
            val params = sender.parameters ?: return
            params.degradationPreference = when (preset) {
                StreamQualityPreset.ULTRA_LOW_LATENCY -> RtpParameters.DegradationPreference.BALANCED
                else -> RtpParameters.DegradationPreference.MAINTAIN_RESOLUTION
            }
            val maxBps = preset.maxBitrateKbps * 1000
            val minBps = SdpBitrateTuner.minBitrateKbpsFor(preset) * 1000
            for (encoding in params.encodings) {
                encoding.maxBitrateBps = maxBps
                encoding.minBitrateBps = minBps.coerceAtMost(maxBps)
                encoding.maxFramerate = preset.fps
                encoding.scaleResolutionDownBy = 1.0
            }
            sender.parameters = params
        }
    }
}
