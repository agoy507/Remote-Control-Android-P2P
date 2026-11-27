package com.agoy507.mdremote

import android.content.Context
import android.content.pm.PackageManager
import androidx.test.core.app.ApplicationProvider
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class ExampleRobolectricTest {

    @Test
    fun `read app name matches flavor`() {
        val context = ApplicationProvider.getApplicationContext<Context>()
        val appName = context.getString(R.string.app_name)
        val expectedName = if (BuildConfig.CONTROLLER_ONLY) "MDremote Controller" else "Multidevice Remote"
        assertEquals(expectedName, appName)
    }

    @Test
    @Suppress("DEPRECATION")
    fun `manifest permissions and services match flavor`() {
        val context = ApplicationProvider.getApplicationContext<Context>()
        val pkgInfo = context.packageManager.getPackageInfo(
            context.packageName,
            PackageManager.GET_SERVICES or PackageManager.GET_PERMISSIONS,
        )
        val serviceNames = pkgInfo.services?.map { it.name }.orEmpty()
        val permissions = pkgInfo.requestedPermissions?.toSet().orEmpty()

        if (BuildConfig.CONTROLLER_ONLY) {
            assertEquals("com.agoy507.mdremote.controller", context.packageName)
            assertFalse(serviceNames.any { it.contains("RemoteAccessibilityService") })
            assertFalse(serviceNames.any { it.contains("RemoteHostService") })
            assertFalse(serviceNames.any { it.contains("RemoteStandbyService") })
            assertFalse(permissions.contains("android.permission.BIND_ACCESSIBILITY_SERVICE"))
            assertFalse(permissions.contains("android.permission.FOREGROUND_SERVICE"))
            assertFalse(permissions.contains("android.permission.FOREGROUND_SERVICE_MEDIA_PROJECTION"))
            assertFalse(permissions.contains("android.permission.POST_NOTIFICATIONS"))
        } else {
            assertEquals("com.agoy507.mdremote", context.packageName)
        }
    }
}
