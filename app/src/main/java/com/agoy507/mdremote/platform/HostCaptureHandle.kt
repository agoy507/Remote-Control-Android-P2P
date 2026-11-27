package com.agoy507.mdremote.platform

import com.agoy507.mdremote.model.StreamQualityPreset

interface HostCaptureHandle {
    fun updateQualityPreset(preset: StreamQualityPreset)
    fun stopAndDispose()
}
