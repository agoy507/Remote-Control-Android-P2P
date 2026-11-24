package com.agoy507.mdremote.ui.components

import androidx.compose.ui.geometry.Offset
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

data class FittedVideoRect(
    val baseWidth: Float,
    val baseHeight: Float,
    val videoLeft: Float,
    val videoTop: Float,
    val scaledWidth: Float,
    val scaledHeight: Float,
)

data class GlViewportCrop(
    val glX: Int,
    val glY: Int,
    val glWidth: Int,
    val glHeight: Int,
    val uLeft: Float,
    val uRight: Float,
    val vTop: Float,
    val vBottom: Float,
)

/**
 * Pure coordinate-mapping and pinch-zoom/pan math shared between [KanvasRemoteScreen]
 * and unit tests so controller touches and virtual cursor positions match the exact
 * aspect-fitted remote frame without letterbox offset distortion.
 */
object RemoteViewportMath {

    fun isPortraitFrame(frameW: Int, frameH: Int): Boolean =
        frameW > 0 && frameH > 0 && frameH > frameW

    fun computeBaseSize(
        viewportW: Float,
        viewportH: Float,
        frameW: Int,
        frameH: Int,
    ): Pair<Float, Float> {
        val vw = viewportW.coerceAtLeast(1f)
        val vh = viewportH.coerceAtLeast(1f)
        val aspect = if (frameW > 0 && frameH > 0) {
            frameW.toFloat() / frameH.toFloat()
        } else {
            16f / 9f
        }
        return if (vw / vh > aspect) {
            val baseH = vh
            val baseW = (baseH * aspect).coerceAtLeast(1f)
            baseW to baseH
        } else {
            val baseW = vw
            val baseH = (baseW / aspect).coerceAtLeast(1f)
            baseW to baseH
        }
    }

    fun clampPan(
        pan: Offset,
        viewportW: Float,
        viewportH: Float,
        baseW: Float,
        baseH: Float,
        zoom: Float,
        bottomInsetPx: Float = 0f,
        alignTop: Boolean = false,
        topAnchorPx: Float = 0f,
    ): Offset {
        val vw = viewportW.coerceAtLeast(1f)
        val vh = viewportH.coerceAtLeast(1f)
        val scaledW = baseW * zoom
        val scaledH = baseH * zoom

        val maxPanX = ((scaledW - vw) / 2f).coerceAtLeast(0f)
        val clampedY = if (alignTop) {
            val usableBottom = (vh - bottomInsetPx.coerceAtLeast(0f)).coerceAtLeast(topAnchorPx + 1f)
            val minPanY = (usableBottom - topAnchorPx - scaledH).coerceAtMost(0f)
            pan.y.coerceIn(minPanY, 0f)
        } else {
            val maxPanY = ((scaledH - vh) / 2f).coerceAtLeast(0f)
            val minPanY = min(-maxPanY, (vh - scaledH) / 2f - bottomInsetPx.coerceAtLeast(0f))
            pan.y.coerceIn(minPanY, maxPanY)
        }

        return Offset(
            x = pan.x.coerceIn(-maxPanX, maxPanX),
            y = clampedY,
        )
    }

    fun computeVideoRect(
        viewportW: Float,
        viewportH: Float,
        baseW: Float,
        baseH: Float,
        zoom: Float,
        pan: Offset,
        alignTop: Boolean = false,
        topAnchorPx: Float = 0f,
    ): FittedVideoRect {
        val scaledW = (baseW * zoom).coerceAtLeast(1f)
        val scaledH = (baseH * zoom).coerceAtLeast(1f)
        val left = (viewportW - scaledW) / 2f + pan.x
        val top = if (alignTop) {
            topAnchorPx + pan.y
        } else {
            (viewportH - scaledH) / 2f + pan.y
        }
        return FittedVideoRect(
            baseWidth = baseW,
            baseHeight = baseH,
            videoLeft = left,
            videoTop = top,
            scaledWidth = scaledW,
            scaledHeight = scaledH,
        )
    }

    fun screenToNorm(screenPos: Offset, rect: FittedVideoRect): Offset {
        val nx = ((screenPos.x - rect.videoLeft) / rect.scaledWidth.coerceAtLeast(1f)).coerceIn(0f, 1f)
        val ny = ((screenPos.y - rect.videoTop) / rect.scaledHeight.coerceAtLeast(1f)).coerceIn(0f, 1f)
        return Offset(nx, ny)
    }

    fun isInsideVideoRect(
        screenPos: Offset,
        rect: FittedVideoRect,
        tolerancePx: Float = 0f,
    ): Boolean {
        val tol = tolerancePx.coerceAtLeast(0f)
        return screenPos.x in (rect.videoLeft - tol)..(rect.videoLeft + rect.scaledWidth + tol) &&
            screenPos.y in (rect.videoTop - tol)..(rect.videoTop + rect.scaledHeight + tol)
    }

    fun normToScreen(normPos: Offset, rect: FittedVideoRect): Offset {
        val sx = rect.videoLeft + normPos.x.coerceIn(0f, 1f) * rect.scaledWidth
        val sy = rect.videoTop + normPos.y.coerceIn(0f, 1f) * rect.scaledHeight
        return Offset(sx, sy)
    }

    fun applyPinchTransform(
        currentZoom: Float,
        currentPan: Offset,
        zoomChange: Float,
        panChange: Offset,
        centroid: Offset,
        viewportW: Float,
        viewportH: Float,
        baseW: Float,
        baseH: Float,
        minZoom: Float = 1f,
        maxZoom: Float = 5f,
        bottomInsetPx: Float = 0f,
        alignTop: Boolean = false,
        topAnchorPx: Float = 0f,
    ): Pair<Float, Offset> {
        val safeZoom = currentZoom.coerceAtLeast(0.01f)
        val newZoom = (safeZoom * zoomChange).coerceIn(minZoom, maxZoom)
        val scaleFactor = newZoom / safeZoom
        val anchor = Offset(viewportW / 2f, if (alignTop) topAnchorPx else viewportH / 2f)

        val anchoredPan = (centroid - anchor) * (1f - scaleFactor) +
            currentPan * scaleFactor +
            panChange

        val clampedPan = clampPan(
            pan = anchoredPan,
            viewportW = viewportW,
            viewportH = viewportH,
            baseW = baseW,
            baseH = baseH,
            zoom = newZoom,
            bottomInsetPx = bottomInsetPx,
            alignTop = alignTop,
            topAnchorPx = topAnchorPx,
        )
        return newZoom to clampedPan
    }

    fun autoPanForCursor(
        cursorNorm: Offset,
        currentPan: Offset,
        viewportW: Float,
        viewportH: Float,
        baseW: Float,
        baseH: Float,
        zoom: Float,
        edgeMarginPx: Float,
        topInsetPx: Float,
        bottomInsetPx: Float,
        alignTop: Boolean = false,
        topAnchorPx: Float = 0f,
    ): Offset {
        if (zoom <= 1.01f && bottomInsetPx <= 0f) return currentPan

        val rect = computeVideoRect(
            viewportW = viewportW,
            viewportH = viewportH,
            baseW = baseW,
            baseH = baseH,
            zoom = zoom,
            pan = currentPan,
            alignTop = alignTop,
            topAnchorPx = topAnchorPx,
        )
        val cursorScreen = normToScreen(cursorNorm, rect)

        val safeLeft = edgeMarginPx
        val safeRight = (viewportW - edgeMarginPx).coerceAtLeast(safeLeft + 1f)
        val safeTop = if (alignTop) {
            (topAnchorPx + edgeMarginPx * 0.5f).coerceAtMost(viewportH * 0.45f)
        } else {
            (topInsetPx + edgeMarginPx).coerceAtMost(viewportH * 0.45f)
        }
        val safeBottom = (viewportH - bottomInsetPx - edgeMarginPx).coerceAtLeast(safeTop + 1f)

        var dx = 0f
        if (cursorScreen.x < safeLeft) {
            dx = safeLeft - cursorScreen.x
        } else if (cursorScreen.x > safeRight) {
            dx = safeRight - cursorScreen.x
        }

        var dy = 0f
        if (cursorScreen.y < safeTop) {
            dy = safeTop - cursorScreen.y
        } else if (cursorScreen.y > safeBottom) {
            dy = safeBottom - cursorScreen.y
        }

        if (abs(dx) < 0.5f && abs(dy) < 0.5f) return currentPan

        return clampPan(
            pan = currentPan + Offset(dx, dy),
            viewportW = viewportW,
            viewportH = viewportH,
            baseW = baseW,
            baseH = baseH,
            zoom = zoom,
            bottomInsetPx = bottomInsetPx,
            alignTop = alignTop,
            topAnchorPx = topAnchorPx,
        )
    }

    fun computeGlCrop(
        viewportW: Float,
        viewportH: Float,
        frameW: Int,
        frameH: Int,
        zoom: Float,
        pan: Offset,
        alignTop: Boolean = false,
        topAnchorPx: Float = 0f,
    ): GlViewportCrop? {
        if (viewportW < 1f || viewportH < 1f) return null
        val (baseW, baseH) = computeBaseSize(viewportW, viewportH, frameW, frameH)
        val rect = computeVideoRect(
            viewportW = viewportW,
            viewportH = viewportH,
            baseW = baseW,
            baseH = baseH,
            zoom = zoom,
            pan = pan,
            alignTop = alignTop,
            topAnchorPx = topAnchorPx,
        )

        val visLeft = max(0f, rect.videoLeft)
        val visRight = min(viewportW, rect.videoLeft + rect.scaledWidth)
        val visTop = max(0f, rect.videoTop)
        val visBottom = min(viewportH, rect.videoTop + rect.scaledHeight)

        if (visRight - visLeft < 1f || visBottom - visTop < 1f) return null

        val uLeft = ((visLeft - rect.videoLeft) / rect.scaledWidth).coerceIn(0f, 1f)
        val uRight = ((visRight - rect.videoLeft) / rect.scaledWidth).coerceIn(0f, 1f)
        val vTop = ((visTop - rect.videoTop) / rect.scaledHeight).coerceIn(0f, 1f)
        val vBottom = ((visBottom - rect.videoTop) / rect.scaledHeight).coerceIn(0f, 1f)

        val vpW = viewportW.toInt().coerceAtLeast(1)
        val vpH = viewportH.toInt().coerceAtLeast(1)
        val glX = visLeft.roundToInt().coerceIn(0, vpW - 1)
        val glY = (viewportH - visBottom).roundToInt().coerceIn(0, vpH - 1)
        val glWidth = (visRight - visLeft).roundToInt().coerceIn(1, vpW - glX)
        val glHeight = (visBottom - visTop).roundToInt().coerceIn(1, vpH - glY)

        return GlViewportCrop(
            glX = glX,
            glY = glY,
            glWidth = glWidth,
            glHeight = glHeight,
            uLeft = uLeft,
            uRight = uRight,
            vTop = vTop,
            vBottom = vBottom,
        )
    }
}
