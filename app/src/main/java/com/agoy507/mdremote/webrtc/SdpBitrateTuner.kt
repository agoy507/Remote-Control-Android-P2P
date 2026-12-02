package com.agoy507.mdremote.webrtc

import com.agoy507.mdremote.model.StreamQualityPreset

/**
 * Pure SDP transform helper that injects Google WebRTC video bitrate hints
 * (`x-google-start-bitrate`, `x-google-min-bitrate`, `x-google-max-bitrate`)
 * onto real video codec payload types so Android screencast sessions do not
 * get stuck at libWebRTC's 300 kbps default ramp-up floor.
 */
object SdpBitrateTuner {
    private val VIDEO_CODECS = setOf("VP8", "VP9", "H264", "H265", "AV1")
    private val RTPMAP_REGEX = Regex("""^a=rtpmap:(\d+)\s+([A-Za-z0-9_-]+)/\d+.*$""")
    private val FMTP_REGEX = Regex("""^a=fmtp:(\d+)\s+(.*)$""")
    private val BITRATE_PARAM_REGEX = Regex("""x-google-(start|min|max)-bitrate=\d+""")

    fun minBitrateKbpsFor(preset: StreamQualityPreset): Int = when (preset) {
        StreamQualityPreset.SHARP_HD -> 1500
        StreamQualityPreset.ULTRA_LOW_LATENCY -> 1200
        StreamQualityPreset.BALANCED -> 900
        StreamQualityPreset.DATA_SAVER -> 350
    }

    fun startBitrateKbpsFor(preset: StreamQualityPreset): Int = when (preset) {
        StreamQualityPreset.SHARP_HD -> 2500
        StreamQualityPreset.ULTRA_LOW_LATENCY -> 2000
        StreamQualityPreset.BALANCED -> 1500
        StreamQualityPreset.DATA_SAVER -> 600
    }

    fun injectVideoBitrateHints(
        sdp: String,
        startKbps: Int,
        minKbps: Int,
        maxKbps: Int,
    ): String {
        if (sdp.isBlank()) return sdp
        val lineSep = if (sdp.contains("\r\n")) "\r\n" else "\n"
        val hasTrailingNewline = sdp.endsWith(lineSep)
        val lines = sdp.split(lineSep).toMutableList()
        if (hasTrailingNewline && lines.isNotEmpty() && lines.last().isEmpty()) {
            lines.removeAt(lines.lastIndex)
        }

        val videoStart = lines.indexOfFirst { it.startsWith("m=video ") }
        if (videoStart < 0) return sdp
        val videoEnd = (videoStart + 1 until lines.size)
            .firstOrNull { lines[it].startsWith("m=") }
            ?: lines.size

        val targetPts = linkedSetOf<String>()
        for (i in (videoStart + 1) until videoEnd) {
            val match = RTPMAP_REGEX.matchEntire(lines[i]) ?: continue
            val pt = match.groupValues[1]
            val codec = match.groupValues[2].uppercase()
            if (codec in VIDEO_CODECS) {
                targetPts.add(pt)
            }
        }
        if (targetPts.isEmpty()) return sdp

        val hintParams = "x-google-start-bitrate=$startKbps;x-google-min-bitrate=$minKbps;x-google-max-bitrate=$maxKbps"
        val ptsWithFmtp = mutableSetOf<String>()

        for (i in (videoStart + 1) until videoEnd) {
            val match = FMTP_REGEX.matchEntire(lines[i]) ?: continue
            val pt = match.groupValues[1]
            if (pt !in targetPts) continue
            ptsWithFmtp.add(pt)
            val existingParams = match.groupValues[2]
                .split(';')
                .map { it.trim() }
                .filter { it.isNotEmpty() && !BITRATE_PARAM_REGEX.matches(it) }
            val merged = if (existingParams.isEmpty()) {
                hintParams
            } else {
                "${existingParams.joinToString(";")};$hintParams"
            }
            lines[i] = "a=fmtp:$pt $merged"
        }

        val missingPts = targetPts - ptsWithFmtp
        if (missingPts.isNotEmpty()) {
            val output = ArrayList<String>(lines.size + missingPts.size)
            for (i in lines.indices) {
                val line = lines[i]
                output.add(line)
                if (i in (videoStart + 1) until videoEnd) {
                    val match = RTPMAP_REGEX.matchEntire(line)
                    if (match != null && match.groupValues[1] in missingPts) {
                        output.add("a=fmtp:${match.groupValues[1]} $hintParams")
                    }
                }
            }
            return output.joinToString(lineSep) + if (hasTrailingNewline) lineSep else ""
        }

        return lines.joinToString(lineSep) + if (hasTrailingNewline) lineSep else ""
    }
}
