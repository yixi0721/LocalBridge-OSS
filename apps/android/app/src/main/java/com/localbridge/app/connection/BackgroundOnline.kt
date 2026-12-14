package com.localbridge.app.connection

import android.content.Context
import android.content.Intent
import androidx.annotation.MainThread
import androidx.core.content.ContextCompat
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow

internal enum class BackgroundOnlineStatus { Stopped, Starting, Running, Restricted, ConnectionFailed }

internal data class BackgroundOnlineState(
    val enabled: Boolean = false,
    val status: BackgroundOnlineStatus = BackgroundOnlineStatus.Stopped,
)

@MainThread
internal object BackgroundOnline {
    private const val preference = "background_online"
    private val current = MutableStateFlow(BackgroundOnlineState())
    val state = current.asStateFlow()

    fun isEnabled(context: Context): Boolean = preferences(context).getBoolean(preference, false)

    fun startIfEnabled(context: Context) {
        if (!isEnabled(context)) return
        if (current.value.status == BackgroundOnlineStatus.Starting ||
            current.value.status == BackgroundOnlineStatus.Running) return
        current.value = BackgroundOnlineState(true, BackgroundOnlineStatus.Starting)
        try {
            ContextCompat.startForegroundService(context, serviceIntent(context))
        } catch (_: IllegalStateException) {
            restricted()
        } catch (_: SecurityException) {
            restricted()
        }
    }

    fun setEnabled(context: Context, enabled: Boolean) {
        preferences(context).edit().putBoolean(preference, enabled).apply()
        if (enabled) {
            current.value = current.value.copy(enabled = true)
            startIfEnabled(context)
        } else {
            val previous = current.value.status
            // An already requested start must reach startForeground before we stop it.
            current.value = if (previous == BackgroundOnlineStatus.Starting) current.value.copy(enabled = false)
                else BackgroundOnlineState()
            if (previous == BackgroundOnlineStatus.Running) context.stopService(serviceIntent(context))
        }
    }

    fun refreshNotification(context: Context) {
        if (current.value.status != BackgroundOnlineStatus.Running) return
        runCatching { context.startService(serviceIntent(context).setAction(BackgroundOnlineService.RefreshNotificationAction)) }
    }

    fun running() { current.value = BackgroundOnlineState(true, BackgroundOnlineStatus.Running) }

    fun restricted() { current.value = current.value.copy(status = BackgroundOnlineStatus.Restricted) }

    fun connectionFailed() { current.value = current.value.copy(status = BackgroundOnlineStatus.ConnectionFailed) }

    fun stopped() {
        if (current.value.status == BackgroundOnlineStatus.Running || !current.value.enabled)
            current.value = current.value.copy(status = BackgroundOnlineStatus.Stopped)
    }

    private fun preferences(context: Context) = context.getSharedPreferences("localbridge", Context.MODE_PRIVATE)

    private fun serviceIntent(context: Context) = Intent(context, BackgroundOnlineService::class.java)
}
