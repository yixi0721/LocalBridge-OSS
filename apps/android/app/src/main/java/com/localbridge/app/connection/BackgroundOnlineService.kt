package com.localbridge.app.connection

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import com.localbridge.app.MainActivity
import com.localbridge.app.R
import kotlin.concurrent.thread

class BackgroundOnlineService : Service() {
    private val main = Handler(Looper.getMainLooper())
    private var lease: AppLanBridge.Lease? = null
    private var loading = false
    private var foreground = false
    private var destroyed = false
    private var displayedComputer: String? = null
    private val powerManager get() = getSystemService(PowerManager::class.java)
    private val peerWakeLock by lazy {
        powerManager.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "LocalBridge:LanSession")
            .apply { setReferenceCounted(false) }
    }
    private val notificationManager get() = getSystemService(NotificationManager::class.java)
    private val refreshNotification = Runnable { updateNotification() }
    private val renewPeerAwake = Runnable { renewWakeLock() }
    private val bridgeChanged: () -> Unit = {
        main.removeCallbacks(refreshNotification)
        main.post(refreshNotification)
    }

    override fun onBind(intent: Intent?) = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == StopAction) {
            BackgroundOnline.setEnabled(this, false)
            stopSelf(startId)
            return START_NOT_STICKY
        }
        if (!foreground) {
            try {
                createChannel()
                ServiceCompat.startForeground(this, NotificationId, createNotification(null),
                    ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE)
                foreground = true
                LanConnectionLog.state("foreground_started power_exempt=${powerManager.isIgnoringBatteryOptimizations(packageName)}")
            } catch (_: IllegalStateException) {
                BackgroundOnline.restricted()
                stopSelf(startId)
                return START_NOT_STICKY
            } catch (_: SecurityException) {
                BackgroundOnline.restricted()
                stopSelf(startId)
                return START_NOT_STICKY
            }
        }
        if (!BackgroundOnline.isEnabled(this)) {
            stopSelf(startId)
            return START_NOT_STICKY
        }
        BackgroundOnline.running()
        if (!loading && lease == null) acquireConnection()
        if (intent?.action == RefreshNotificationAction) updateNotification(force = true)
        return START_STICKY
    }

    private fun updateNotification(force: Boolean = false) {
        if (destroyed || !foreground) return
        val bridge = lease?.bridge
        val computer = bridge?.backgroundComputerName
        if (bridge?.hasOnlinePeer == true) {
            if (!peerWakeLock.isHeld) renewWakeLock()
            else if (bridge.hasVerificationCodeTarget) VerificationCodeAccess.requestRebindIfDisconnected(this)
        } else releaseWakeLock()
        if (force || computer != displayedComputer) {
            displayedComputer = computer
            notificationManager.notify(NotificationId, createNotification(computer))
            LanConnectionLog.state(if (computer == null) "notification_waiting" else "notification_online")
        }
    }

    private fun renewWakeLock() {
        main.removeCallbacks(renewPeerAwake)
        val bridge = lease?.bridge
        if (destroyed || !foreground || bridge?.hasOnlinePeer != true) {
            releaseWakeLock()
            return
        }
        // The user opted in to keeping the live LAN session usable while the screen is off.
        peerWakeLock.acquire(60_000)
        main.postDelayed(renewPeerAwake, 40_000)
        if (bridge.hasVerificationCodeTarget) VerificationCodeAccess.requestRebindIfDisconnected(this)
    }

    private fun releaseWakeLock() {
        main.removeCallbacks(renewPeerAwake)
        if (peerWakeLock.isHeld) peerWakeLock.release()
    }

    private fun acquireConnection() {
        val retained = AppLanBridge.current()?.let(AppLanBridge::retain)
        if (retained != null) {
            observeConnection(retained)
            return
        }
        loading = true
        thread(name = "LocalBridge background connection") {
            val acquired = runCatching { AppLanBridge.acquire(applicationContext) }.getOrNull()
            main.post {
                loading = false
                if (destroyed || !BackgroundOnline.isEnabled(this)) acquired?.close()
                else if (acquired != null) observeConnection(acquired)
                else {
                    BackgroundOnline.connectionFailed()
                    stopSelf()
                }
            }
        }
    }

    private fun observeConnection(connection: AppLanBridge.Lease) {
        lease = connection
        connection.bridge.addListener(bridgeChanged)
        refreshNotification.run()
    }

    override fun onDestroy() {
        destroyed = true
        lease?.bridge?.removeListener(bridgeChanged)
        main.removeCallbacks(refreshNotification)
        releaseWakeLock()
        lease?.close()
        lease = null
        if (foreground) {
            stopForeground(STOP_FOREGROUND_REMOVE)
            BackgroundOnline.stopped()
            LanConnectionLog.state("foreground_stopped")
        }
        super.onDestroy()
    }

    private fun createChannel() {
        val channel = NotificationChannel(ChannelId, getString(R.string.background_online), NotificationManager.IMPORTANCE_LOW)
        channel.setSound(null, null)
        channel.enableVibration(false)
        channel.setShowBadge(false)
        notificationManager.createNotificationChannel(channel)
    }

    private fun createNotification(computer: String?): Notification {
        val openApp = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java)
            .setAction(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP), PendingIntent.FLAG_IMMUTABLE)
        val stop = PendingIntent.getService(this, 1, Intent(this, BackgroundOnlineService::class.java)
            .setAction(StopAction), PendingIntent.FLAG_IMMUTABLE)
        val message = if (computer == null) getString(R.string.background_online_waiting)
            else getString(R.string.background_online_connected, computer)
        return NotificationCompat.Builder(this, ChannelId)
            .setSmallIcon(R.drawable.ic_background_online)
            .setContentTitle(getString(R.string.app_name))
            .setContentText(message)
            .setContentIntent(openApp)
            .addAction(0, getString(R.string.background_online_stop), stop)
            .setOngoing(true)
            .setSilent(true)
            .setOnlyAlertOnce(true)
            .setShowWhen(false)
            .setVisibility(NotificationCompat.VISIBILITY_PRIVATE)
            .setForegroundServiceBehavior(NotificationCompat.FOREGROUND_SERVICE_IMMEDIATE)
            .build()
    }

    internal companion object {
        const val StopAction = "com.localbridge.app.STOP_BACKGROUND_ONLINE"
        const val RefreshNotificationAction = "com.localbridge.app.REFRESH_BACKGROUND_NOTIFICATION"
        const val ChannelId = "background_online"
        const val NotificationId = 201
    }
}
