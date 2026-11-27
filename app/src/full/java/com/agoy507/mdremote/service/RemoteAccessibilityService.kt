package com.agoy507.mdremote.service

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.content.ComponentName
import android.content.Context
import android.graphics.Path
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.text.TextUtils
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import com.agoy507.mdremote.model.RemoteSystemAction
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

object AccessibilityBridge {
    private var activeService: RemoteAccessibilityService? = null

    @Volatile var captureWidth: Int = 0
        private set
    @Volatile var captureHeight: Int = 0
        private set

    private val _isConnected = MutableStateFlow(false)
    val isConnected: StateFlow<Boolean> = _isConnected.asStateFlow()

    internal fun attach(service: RemoteAccessibilityService) {
        activeService = service
        _isConnected.value = true
    }

    internal fun detach(service: RemoteAccessibilityService) {
        if (activeService === service) {
            activeService = null
            _isConnected.value = false
        }
    }

    fun updateCaptureDimensions(width: Int, height: Int) {
        captureWidth = width.coerceAtLeast(0)
        captureHeight = height.coerceAtLeast(0)
    }

    fun isAccessibilityEnabledInSettings(context: Context): Boolean {
        val expectedComponent = ComponentName(context, RemoteAccessibilityService::class.java)
        val enabledServices = Settings.Secure.getString(
            context.contentResolver,
            Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES,
        ) ?: return false

        val splitter = TextUtils.SimpleStringSplitter(':')
        splitter.setString(enabledServices)
        while (splitter.hasNext()) {
            val component = ComponentName.unflattenFromString(splitter.next())
            if (component == expectedComponent) return true
        }
        return _isConnected.value
    }

    fun dispatchTap(xNorm: Float, yNorm: Float, isLongPress: Boolean): Boolean =
        activeService?.performNormalizedTap(xNorm, yNorm, isLongPress) ?: false

    fun dispatchSwipe(
        startX: Float,
        startY: Float,
        endX: Float,
        endY: Float,
        durationMs: Long,
    ): Boolean = activeService?.performNormalizedSwipe(startX, startY, endX, endY, durationMs) ?: false

    fun dispatchSystemAction(action: RemoteSystemAction): Boolean =
        activeService?.performRemoteSystemAction(action) ?: false

    fun dispatchTextInput(text: String): Boolean =
        activeService?.performRemoteTextInput(text) ?: false

    fun dispatchBackspace(): Boolean =
        activeService?.performRemoteBackspace() ?: false
}

class RemoteAccessibilityService : AccessibilityService() {

    private val mainHandler = Handler(Looper.getMainLooper())
    private val pendingGestures = ArrayDeque<GestureDescription>()
    private var isDispatchingGesture = false

    private val gestureWatchdogRunnable = Runnable {
        if (isDispatchingGesture) {
            isDispatchingGesture = false
            drainGestureQueueOnMain()
        }
    }

    override fun onServiceConnected() {
        super.onServiceConnected()
        AccessibilityBridge.attach(this)
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {
        // Events not buffered; gestures are injected on demand from encrypted P2P commands.
    }

    override fun onInterrupt() {
        // No continuous speech/feedback resources held.
    }

    override fun onDestroy() {
        mainHandler.removeCallbacksAndMessages(null)
        pendingGestures.clear()
        isDispatchingGesture = false
        AccessibilityBridge.detach(this)
        super.onDestroy()
    }

    fun performNormalizedTap(xNorm: Float, yNorm: Float, isLongPress: Boolean): Boolean {
        val (w, h) = HostDisplayHelper.getRealDisplayDimensions(this)
        val (x, y) = HostDisplayHelper.mapNormalizedToDisplayPixel(
            xNorm = xNorm,
            yNorm = yNorm,
            realWidth = w,
            realHeight = h,
            captureWidth = AccessibilityBridge.captureWidth,
            captureHeight = AccessibilityBridge.captureHeight,
        )
        val path = Path().apply {
            moveTo(x, y)
        }
        val duration = if (isLongPress) 600L else 35L
        val stroke = GestureDescription.StrokeDescription(path, 0L, duration)
        val gesture = GestureDescription.Builder().addStroke(stroke).build()
        return enqueueGesture(gesture)
    }

    fun performNormalizedSwipe(
        startXNorm: Float,
        startYNorm: Float,
        endXNorm: Float,
        endYNorm: Float,
        durationMs: Long,
    ): Boolean {
        val (w, h) = HostDisplayHelper.getRealDisplayDimensions(this)
        val capW = AccessibilityBridge.captureWidth
        val capH = AccessibilityBridge.captureHeight
        val (sx, sy) = HostDisplayHelper.mapNormalizedToDisplayPixel(
            xNorm = startXNorm,
            yNorm = startYNorm,
            realWidth = w,
            realHeight = h,
            captureWidth = capW,
            captureHeight = capH,
        )
        val (ex, ey) = HostDisplayHelper.mapNormalizedToDisplayPixel(
            xNorm = endXNorm,
            yNorm = endYNorm,
            realWidth = w,
            realHeight = h,
            captureWidth = capW,
            captureHeight = capH,
        )
        val path = Path().apply {
            moveTo(sx, sy)
            lineTo(ex, ey)
        }
        val clampedDuration = durationMs.coerceIn(50L, 2000L)
        val stroke = GestureDescription.StrokeDescription(path, 0L, clampedDuration)
        val gesture = GestureDescription.Builder().addStroke(stroke).build()
        return enqueueGesture(gesture)
    }

    private fun enqueueGesture(gesture: GestureDescription): Boolean {
        if (Looper.myLooper() == Looper.getMainLooper()) {
            enqueueGestureOnMain(gesture)
        } else {
            mainHandler.post { enqueueGestureOnMain(gesture) }
        }
        return true
    }

    private fun enqueueGestureOnMain(gesture: GestureDescription) {
        if (pendingGestures.size >= MAX_PENDING_GESTURES) {
            pendingGestures.removeFirst()
        }
        pendingGestures.addLast(gesture)
        if (!isDispatchingGesture) {
            drainGestureQueueOnMain()
        }
    }

    private fun drainGestureQueueOnMain() {
        if (isDispatchingGesture) return
        val next = pendingGestures.removeFirstOrNull() ?: return
        isDispatchingGesture = true
        mainHandler.removeCallbacks(gestureWatchdogRunnable)
        mainHandler.postDelayed(gestureWatchdogRunnable, GESTURE_WATCHDOG_MS)

        val accepted = dispatchGesture(
            next,
            object : GestureResultCallback() {
                override fun onCompleted(gestureDescription: GestureDescription?) {
                    onGestureFinishedOnMain()
                }

                override fun onCancelled(gestureDescription: GestureDescription?) {
                    onGestureFinishedOnMain()
                }
            },
            mainHandler,
        )
        if (!accepted) {
            mainHandler.removeCallbacks(gestureWatchdogRunnable)
            isDispatchingGesture = false
            pendingGestures.clear()
        }
    }

    private fun onGestureFinishedOnMain() {
        mainHandler.removeCallbacks(gestureWatchdogRunnable)
        isDispatchingGesture = false
        drainGestureQueueOnMain()
    }

    fun performRemoteSystemAction(action: RemoteSystemAction): Boolean {
        return when (action) {
            RemoteSystemAction.BACK -> performGlobalAction(GLOBAL_ACTION_BACK)
            RemoteSystemAction.HOME -> performGlobalAction(GLOBAL_ACTION_HOME)
            RemoteSystemAction.RECENTS -> performGlobalAction(GLOBAL_ACTION_RECENTS)
            RemoteSystemAction.NOTIFICATIONS -> performGlobalAction(GLOBAL_ACTION_NOTIFICATIONS)
            RemoteSystemAction.LOCK_SCREEN -> {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                    performGlobalAction(GLOBAL_ACTION_LOCK_SCREEN)
                } else {
                    false
                }
            }
        }
    }

    fun performRemoteTextInput(text: String): Boolean {
        val root = rootInActiveWindow ?: return false
        val focused = root.findFocus(AccessibilityNodeInfo.FOCUS_INPUT) ?: findFirstEditableNode(root) ?: return false
        val existing = focused.text?.toString().orEmpty()
        val args = Bundle().apply {
            putCharSequence(
                AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE,
                existing + text,
            )
        }
        return focused.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
    }

    fun performRemoteBackspace(): Boolean {
        val root = rootInActiveWindow ?: return false
        val focused = root.findFocus(AccessibilityNodeInfo.FOCUS_INPUT) ?: findFirstEditableNode(root) ?: return false
        val existing = focused.text?.toString().orEmpty()
        if (existing.isEmpty()) return false
        val args = Bundle().apply {
            putCharSequence(
                AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE,
                existing.dropLast(1),
            )
        }
        return focused.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
    }

    private fun findFirstEditableNode(node: AccessibilityNodeInfo): AccessibilityNodeInfo? {
        if (node.isEditable && node.isEnabled) return node
        for (i in 0 until node.childCount) {
            val child = node.getChild(i) ?: continue
            val match = findFirstEditableNode(child)
            if (match != null) return match
        }
        return null
    }

    companion object {
        private const val MAX_PENDING_GESTURES = 8
        private const val GESTURE_WATCHDOG_MS = 1500L
    }
}
