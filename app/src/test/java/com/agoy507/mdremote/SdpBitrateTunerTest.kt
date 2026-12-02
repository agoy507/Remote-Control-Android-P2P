package com.agoy507.mdremote

import com.agoy507.mdremote.model.StreamQualityPreset
import com.agoy507.mdremote.webrtc.SdpBitrateTuner
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SdpBitrateTunerTest {

    @Test
    fun `injectVideoBitrateHints updates existing fmtp and adds missing fmtp only for video codecs`() {
        val rawSdp = listOf(
            "v=0",
            "m=video 9 UDP/TLS/RTP/SAVPF 96 97 98 99",
            "a=rtpmap:96 VP8/90000",
            "a=rtpmap:97 rtx/90000",
            "a=fmtp:97 apt=96",
            "a=rtpmap:98 H264/90000",
            "a=fmtp:98 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f;x-google-start-bitrate=300",
            "a=rtpmap:99 red/90000",
            "m=application 9 UDP/DTLS/SCTP webrtc-datachannel",
            "a=sctp-port:5000",
            "",
        ).joinToString("\r\n")

        val tuned = SdpBitrateTuner.injectVideoBitrateHints(
            sdp = rawSdp,
            startKbps = 2500,
            minKbps = 1500,
            maxKbps = 5500,
        )

        assertTrue(tuned.contains("a=rtpmap:96 VP8/90000\r\na=fmtp:96 x-google-start-bitrate=2500;x-google-min-bitrate=1500;x-google-max-bitrate=5500\r\n"))
        assertTrue(tuned.contains("a=fmtp:98 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f;x-google-start-bitrate=2500;x-google-min-bitrate=1500;x-google-max-bitrate=5500\r\n"))
        assertFalse(tuned.contains("x-google-start-bitrate=300"))
        assertTrue(tuned.contains("a=fmtp:97 apt=96\r\n"))
        assertFalse(tuned.contains("a=fmtp:99"))
    }

    @Test
    fun `preset bitrate floor stays strictly below max bitrate`() {
        for (preset in StreamQualityPreset.entries) {
            val min = SdpBitrateTuner.minBitrateKbpsFor(preset)
            val start = SdpBitrateTuner.startBitrateKbpsFor(preset)
            assertTrue("min <= start for $preset", min <= start)
            assertTrue("start <= max for $preset", start <= preset.maxBitrateKbps)
            assertTrue("min >= 300 for $preset", min >= 300)
        }
        assertEquals(1500, SdpBitrateTuner.minBitrateKbpsFor(StreamQualityPreset.SHARP_HD))
        assertEquals(2500, SdpBitrateTuner.startBitrateKbpsFor(StreamQualityPreset.SHARP_HD))
    }
}
