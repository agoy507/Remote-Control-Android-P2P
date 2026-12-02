package com.agoy507.mdremote.platform

import com.agoy507.mdremote.model.StreamQualityPreset

interface HostCaptureHandle {
    fun currentPreset(): StreamQualityPreset
    fun updateQualityPreset(preset: StreamQualityPreset)
    fun reapplyBitrateLimit()
    fun stopAndDispose()
}
