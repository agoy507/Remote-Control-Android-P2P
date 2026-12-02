package com.agoy507.mdremote

import com.agoy507.mdremote.model.StreamQualityPreset
import com.agoy507.mdremote.service.HostDisplayHelper
import org.junit.Assert.assertEquals
import org.junit.Test

class HostDisplayHelperTest {

    @Test
    fun `computeCaptureDimensionsForPreset caps long edge and keeps even aspect-matched sizes`() {
        assertEquals(
            1080 to 2400,
            HostDisplayHelper.computeCaptureDimensionsForPreset(1080, 2400, StreamQualityPreset.SHARP_HD),
        )
        assertEquals(
            720 to 1600,
            HostDisplayHelper.computeCaptureDimensionsForPreset(1080, 2400, StreamQualityPreset.BALANCED),
        )
        assertEquals(
            540 to 1200,
            HostDisplayHelper.computeCaptureDimensionsForPreset(1080, 2400, StreamQualityPreset.DATA_SAVER),
        )
        assertEquals(
            1080 to 2340,
            HostDisplayHelper.computeCaptureDimensionsForPreset(1080, 2340, StreamQualityPreset.SHARP_HD),
        )
        assertEquals(
            2400 to 1080,
            HostDisplayHelper.computeCaptureDimensionsForPreset(2400, 1080, StreamQualityPreset.SHARP_HD),
        )
        assertEquals(
            1080 to 2400,
            HostDisplayHelper.computeCaptureDimensionsForPreset(1440, 3200, StreamQualityPreset.SHARP_HD),
        )
    }

    @Test
    fun `mapNormalizedToDisplayPixel handles exact aspect, fallback, and letterboxed capture`() {
        val (exactX, exactY) = HostDisplayHelper.mapNormalizedToDisplayPixel(
            xNorm = 0.5f,
            yNorm = 0.5f,
            realWidth = 1080,
            realHeight = 2400,
            captureWidth = 720,
            captureHeight = 1600,
        )
        assertEquals(539.5f, exactX, 0.01f)
        assertEquals(1199.5f, exactY, 0.01f)

        val (fallbackX, fallbackY) = HostDisplayHelper.mapNormalizedToDisplayPixel(
            xNorm = 0.25f,
            yNorm = 0.75f,
            realWidth = 1080,
            realHeight = 2400,
            captureWidth = 0,
            captureHeight = 0,
        )
        assertEquals(269.75f, fallbackX, 0.01f)
        assertEquals(1799.25f, fallbackY, 0.01f)

        // Landscape host 2400x1080 temporarily inside portrait 720x1600 VirtualDisplay -> contentY in [638..962]
        val (topEdgeX, topEdgeY) = HostDisplayHelper.mapNormalizedToDisplayPixel(
            xNorm = 0.5f,
            yNorm = 638f / 1600f,
            realWidth = 2400,
            realHeight = 1080,
            captureWidth = 720,
            captureHeight = 1600,
        )
        assertEquals(1199.5f, topEdgeX, 0.5f)
        assertEquals(1f, topEdgeY, 0.5f)

        val (botEdgeX, botEdgeY) = HostDisplayHelper.mapNormalizedToDisplayPixel(
            xNorm = 0.5f,
            yNorm = 962f / 1600f,
            realWidth = 2400,
            realHeight = 1080,
            captureWidth = 720,
            captureHeight = 1600,
        )
        assertEquals(1199.5f, botEdgeX, 0.5f)
        assertEquals(1079f, botEdgeY, 0.5f)
    }
}
