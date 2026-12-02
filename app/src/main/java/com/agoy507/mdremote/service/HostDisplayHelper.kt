package com.agoy507.mdremote.service

import android.content.Context
import android.hardware.display.DisplayManager
import android.os.Build
import android.util.DisplayMetrics
import android.view.Display
import android.view.Surface
import android.view.WindowManager
import com.agoy507.mdremote.model.StreamQualityPreset
import kotlin.math.roundToInt

/**
 * Shared display dimension, VirtualDisplay capture sizing, and un-letterboxed touch mapping
 * utilities so WebRTC capture dimensions and AccessibilityService coordinate injection agree.
 */
object HostDisplayHelper {

    fun getRealDisplayDimensions(context: Context): Pair<Int, Int> {
        val dmService = context.getSystemService(Context.DISPLAY_SERVICE) as? DisplayManager
        val defaultDisplay = dmService?.getDisplay(Display.DEFAULT_DISPLAY)

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val displayCtx = defaultDisplay?.let { context.createDisplayContext(it) } ?: context
            val wm = displayCtx.getSystemService(Context.WINDOW_SERVICE) as? WindowManager
            if (wm != null) {
                val bounds = wm.maximumWindowMetrics.bounds
                if (bounds.width() > 0 && bounds.height() > 0) {
                    return bounds.width() to bounds.height()
                }
            }
        } else {
            if (defaultDisplay != null) {
                val dm = DisplayMetrics()
                @Suppress("DEPRECATION")
                defaultDisplay.getRealMetrics(dm)
                if (dm.widthPixels > 0 && dm.heightPixels > 0) {
                    return dm.widthPixels to dm.heightPixels
                }
            }
            val wm = context.getSystemService(Context.WINDOW_SERVICE) as? WindowManager
            if (wm != null) {
                val dm = DisplayMetrics()
                @Suppress("DEPRECATION")
                wm.defaultDisplay?.getRealMetrics(dm)
                if (dm.widthPixels > 0 && dm.heightPixels > 0) {
                    return dm.widthPixels to dm.heightPixels
                }
            }
        }

        if (defaultDisplay != null) {
            val mode = defaultDisplay.mode
            val physW = mode.physicalWidth
            val physH = mode.physicalHeight
            if (physW > 0 && physH > 0) {
                val rot = defaultDisplay.rotation
                return if (rot == Surface.ROTATION_90 || rot == Surface.ROTATION_270) {
                    physH to physW
                } else {
                    physW to physH
                }
            }
        }

        val fallback = context.resources.displayMetrics
        return fallback.widthPixels.coerceAtLeast(1) to fallback.heightPixels.coerceAtLeast(1)
    }

    fun computeCaptureDimensions(
        realWidth: Int,
        realHeight: Int,
        maxShortSide: Int,
        maxLongSide: Int,
    ): Pair<Int, Int> {
        val isPortrait = realHeight >= realWidth
        val realShort = minOf(realWidth, realHeight).coerceAtLeast(16)
        val realLong = maxOf(realWidth, realHeight).coerceAtLeast(16)

        val scale = minOf(
            1.0,
            maxShortSide.toDouble() / realShort,
            maxLongSide.toDouble() / realLong,
        )
        // WebRTC H.264 / VP8 encoders require even dimensions
        val capShort = (((realShort * scale).roundToInt().coerceAtLeast(16)) / 2) * 2
        val capLong = (((realLong * scale).roundToInt().coerceAtLeast(16)) / 2) * 2

        return if (isPortrait) {
            capShort to capLong
        } else {
            capLong to capShort
        }
    }

    fun computeCaptureDimensionsForPreset(
        realWidth: Int,
        realHeight: Int,
        preset: StreamQualityPreset,
    ): Pair<Int, Int> {
        val maxShort = minOf(preset.maxWidth, preset.maxHeight)
        val maxLong = when (preset) {
            StreamQualityPreset.SHARP_HD -> 2400
            StreamQualityPreset.ULTRA_LOW_LATENCY,
            StreamQualityPreset.BALANCED -> 1600
            StreamQualityPreset.DATA_SAVER -> 1280
        }
        return computeCaptureDimensions(realWidth, realHeight, maxShort, maxLong)
    }

    fun mapNormalizedToDisplayPixel(
        xNorm: Float,
        yNorm: Float,
        realWidth: Int,
        realHeight: Int,
        captureWidth: Int,
        captureHeight: Int,
    ): Pair<Float, Float> {
        val safeW = realWidth.coerceAtLeast(2)
        val safeH = realHeight.coerceAtLeast(2)
        val clampedX = xNorm.coerceIn(0f, 1f)
        val clampedY = yNorm.coerceIn(0f, 1f)

        val (realNormX, realNormY) = if (captureWidth > 0 && captureHeight > 0) {
            val scale = minOf(captureWidth.toFloat() / safeW, captureHeight.toFloat() / safeH)
            val contentW = (safeW * scale).coerceAtLeast(1f)
            val contentH = (safeH * scale).coerceAtLeast(1f)
            val offsetX = (captureWidth - contentW) / 2f
            val offsetY = (captureHeight - contentH) / 2f
            val nx = ((clampedX * captureWidth - offsetX) / contentW).coerceIn(0f, 1f)
            val ny = ((clampedY * captureHeight - offsetY) / contentH).coerceIn(0f, 1f)
            nx to ny
        } else {
            clampedX to clampedY
        }

        val px = (realNormX * (safeW - 1)).coerceIn(1f, (safeW - 1).toFloat())
        val py = (realNormY * (safeH - 1)).coerceIn(1f, (safeH - 1).toFloat())
        return px to py
    }
}
