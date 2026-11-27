package com.agoy507.mdremote.platform

import android.content.Context
import android.content.Intent
import androidx.compose.material3.SnackbarHostState
import androidx.compose.runtime.Composable
import com.agoy507.mdremote.model.DeviceIdentity
import com.agoy507.mdremote.model.HostStatus
import com.agoy507.mdremote.model.IncomingConnectionRequest
import com.agoy507.mdremote.model.RemoteSystemAction
import com.agoy507.mdremote.model.SignalingStatus
import com.agoy507.mdremote.model.StreamQualityPreset
import com.agoy507.mdremote.model.TrustedDeviceEntry
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import org.webrtc.EglBase
import org.webrtc.PeerConnection
import org.webrtc.PeerConnectionFactory

/**
 * Implementasi stub untuk build flavor Controller-only:
 * bebas dari AccessibilityService, MediaProjection, ScreenCapturerAndroid, dan Foreground Service.
 */
object HostPlatformBridge {
    const val IS_CONTROLLER_ONLY: Boolean = true

    val isAccessibilityConnected: StateFlow<Boolean> = MutableStateFlow(false).asStateFlow()

    fun isAccessibilityEnabledInSettings(context: Context): Boolean = false

    fun startStandbyService(context: Context) = Unit

    fun updateStandbyStatus(context: Context, statusText: String) = Unit

    fun startHostService(context: Context, projectionData: Intent) = Unit

    fun updateHostNotification(context: Context, statusText: String) = Unit

    fun stopHostService(context: Context) = Unit

    fun clearCaptureDimensions() = Unit

    fun dispatchTap(xNorm: Float, yNorm: Float, isLongPress: Boolean) = Unit

    fun dispatchSwipe(startX: Float, startY: Float, endX: Float, endY: Float, durationMs: Long) = Unit

    fun dispatchBackspace() = Unit

    fun dispatchTextInput(text: String) = Unit

    fun dispatchSystemAction(action: RemoteSystemAction) = Unit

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
        onError("Mode Host tidak tersedia di versi Controller-only.")
        return null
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
    ) = Unit

    @Composable
    fun RenderIncomingApprovalDialog(
        request: IncomingConnectionRequest,
        onApprove: () -> Unit,
        onReject: () -> Unit,
    ) = Unit
}
