package com.localbridge.app

import android.Manifest
import android.app.ActivityManager
import android.app.NotificationManager
import android.content.ActivityNotFoundException
import android.content.Intent
import android.content.pm.ApplicationInfo
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.widget.Toast
import androidx.activity.viewModels
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.core.view.WindowCompat
import com.localbridge.app.connection.BackgroundOnline
import com.localbridge.app.connection.BackgroundOnlineService
import com.localbridge.app.connection.BackgroundOnlineStatus
import com.localbridge.app.connection.VerificationCodeAccess

internal data class VerificationCodeAccessUi(val granted: Boolean, val hasSmsSource: Boolean)

class MainActivity : ComponentActivity() {
    private val connectionModel by viewModels<ConnectionViewModel>()
    private var verificationCodeAccess by mutableStateOf(VerificationCodeAccessUi(false, false))
    private var preview by mutableStateOf(false)
    private var backgroundRestricted by mutableStateOf(false)
    private var backgroundNotificationHidden by mutableStateOf(false)
    private val isHonorDevice = Build.MANUFACTURER.equals("HONOR", ignoreCase = true) || Build.BRAND.equals("HONOR", ignoreCase = true)
    private val backgroundNotificationPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) {
        BackgroundOnline.setEnabled(this, true)
        refreshBackgroundRestrictions()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        val preferences = getSharedPreferences("localbridge", MODE_PRIVATE)
        val savedTheme = ThemeMode.entries.firstOrNull { it.name == preferences.getString("theme", null) }
        preview = applicationInfo.flags and ApplicationInfo.FLAG_DEBUGGABLE != 0 && intent.action != Intent.ACTION_SEND &&
            intent.action != Intent.ACTION_SEND_MULTIPLE &&
            intent.getBooleanExtra("preview", false)
        if (savedInstanceState == null) receiveShare(intent)
        if (!preview) connectionModel.start()
        setContent {
            var mode by remember { mutableStateOf(savedTheme ?: ThemeMode.System) }
            val background by BackgroundOnline.state.collectAsState()
            val backgroundIssue = when {
                !background.enabled -> null
                backgroundRestricted || background.status == BackgroundOnlineStatus.Restricted ->
                    if (isHonorDevice) BackgroundOnlineIssue.HonorLimit else BackgroundOnlineIssue.SystemLimit
                background.status == BackgroundOnlineStatus.ConnectionFailed -> BackgroundOnlineIssue.ConnectionFailed
                backgroundNotificationHidden -> BackgroundOnlineIssue.NotificationsHidden
                else -> null
            }
            val backgroundSettings = if (preview) null else BackgroundOnlineSettingsUi(
                background.enabled, backgroundIssue, ::changeBackgroundOnline, ::resolveBackgroundIssue,
            )
            BridgeTheme(mode) { isDark ->
                SideEffect {
                    WindowCompat.getInsetsController(window, window.decorView).apply {
                        isAppearanceLightStatusBars = !isDark
                        isAppearanceLightNavigationBars = !isDark
                    }
                }
                BridgeApp(mode, preview, if (preview) null else connectionModel.bridge,
                    !preview && connectionModel.failed, { connectionModel.start() },
                    verificationCodeAccess, ::openVerificationCodeAccess, backgroundSettings,
                    connectionModel.pendingShares.firstOrNull(), connectionModel::finishShare) { selection ->
                    mode = selection
                    preferences.edit().putString("theme", selection.name).apply()
                }
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        receiveShare(intent)
    }

    private fun receiveShare(intent: Intent) {
        val share = SharedContent.fromIntent(intent) ?: return
        setIntent(Intent(Intent.ACTION_MAIN).setComponent(componentName))
        preview = false
        connectionModel.start()
        if (!connectionModel.addShare(share)) {
            Toast.makeText(this, "请先处理待发送的分享", Toast.LENGTH_SHORT).show()
        }
    }

    override fun onResume() {
        super.onResume()
        verificationCodeAccess = VerificationCodeAccessUi(
            VerificationCodeAccess.isGranted(this), VerificationCodeAccess.smsPackage(this) != null,
        )
        if (!preview) {
            BackgroundOnline.startIfEnabled(this)
            refreshBackgroundRestrictions()
            connectionModel.bridge?.refreshVerificationCodeMode()
            VerificationCodeAccess.requestRebindIfDisconnected(this)
        }
    }

    private fun changeBackgroundOnline(enabled: Boolean) {
        if (enabled && Build.VERSION.SDK_INT >= 33) {
            val permission = Manifest.permission.POST_NOTIFICATIONS
            val preferences = getSharedPreferences("localbridge", MODE_PRIVATE)
            val asked = preferences.getBoolean("background_notification_requested", false)
            if (checkSelfPermission(permission) != PackageManager.PERMISSION_GRANTED &&
                (!asked || shouldShowRequestPermissionRationale(permission))) {
                preferences.edit().putBoolean("background_notification_requested", true).apply()
                backgroundNotificationPermission.launch(permission)
                return
            }
        }
        BackgroundOnline.setEnabled(this, enabled)
        refreshBackgroundRestrictions()
    }

    private fun refreshBackgroundRestrictions() {
        backgroundRestricted = Build.VERSION.SDK_INT >= 28 && getSystemService(ActivityManager::class.java).isBackgroundRestricted
        val notifications = getSystemService(NotificationManager::class.java)
        val hidden = !notifications.areNotificationsEnabled() ||
            notifications.getNotificationChannel(BackgroundOnlineService.ChannelId)?.importance == NotificationManager.IMPORTANCE_NONE
        if (backgroundNotificationHidden && !hidden) BackgroundOnline.refreshNotification(this)
        backgroundNotificationHidden = hidden
    }

    private fun resolveBackgroundIssue(issue: BackgroundOnlineIssue) {
        val details = Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.fromParts("package", packageName, null))
        when (issue) {
            BackgroundOnlineIssue.ConnectionFailed -> BackgroundOnline.startIfEnabled(this)
            BackgroundOnlineIssue.NotificationsHidden -> {
                val intent = if (getSystemService(NotificationManager::class.java).areNotificationsEnabled()) {
                    Intent(Settings.ACTION_CHANNEL_NOTIFICATION_SETTINGS)
                        .putExtra(Settings.EXTRA_CHANNEL_ID, BackgroundOnlineService.ChannelId)
                } else Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS)
                if (!openSystemSettings(intent.putExtra(Settings.EXTRA_APP_PACKAGE, packageName))) openSystemSettings(details)
            }
            BackgroundOnlineIssue.SystemLimit -> openSystemSettings(details)
            BackgroundOnlineIssue.HonorLimit -> {
                val startupManager = "com.hihonor.systemmanager"
                val launchPages = listOf("startupmgr.ui.StartupNormalAppListActivity", "appcontrol.activity.StartupAppControlActivity")
                if (launchPages.none { openSystemSettings(Intent().setClassName(startupManager, "$startupManager.$it")) } &&
                    !openSystemSettings(Intent(Settings.ACTION_SETTINGS))) openSystemSettings(details)
            }
        }
    }

    private fun openVerificationCodeAccess(): Boolean {
        if (Build.VERSION.SDK_INT >= 30) {
            val detail = Intent(Settings.ACTION_NOTIFICATION_LISTENER_DETAIL_SETTINGS)
                .putExtra(Settings.EXTRA_NOTIFICATION_LISTENER_COMPONENT_NAME, VerificationCodeAccess.component(this).flattenToString())
            if (openSystemSettings(detail)) return true
        }
        return openSystemSettings(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS))
    }

    private fun openSystemSettings(intent: Intent): Boolean = try {
        startActivity(intent)
        true
    } catch (_: ActivityNotFoundException) { false }
      catch (_: SecurityException) { false }
}
