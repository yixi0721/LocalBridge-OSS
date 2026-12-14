package com.localbridge.app

import android.app.Application
import android.os.Handler
import android.os.Looper
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.lifecycle.AndroidViewModel
import com.localbridge.app.connection.AppLanBridge
import com.localbridge.app.connection.LanBridge
import kotlin.concurrent.thread

internal class ConnectionViewModel(application: Application) : AndroidViewModel(application) {
    private val main = Handler(Looper.getMainLooper())
    private var loading = false
    private var cleared = false
    private var lease: AppLanBridge.Lease? = null
    var bridge by mutableStateOf<LanBridge?>(null)
        private set
    var failed by mutableStateOf(false)
        private set
    var pendingShares by mutableStateOf(emptyList<SharedContent>())
        private set

    fun addShare(share: SharedContent): Boolean {
        if (pendingShares.size >= 8) return false
        pendingShares = pendingShares + share
        return true
    }

    fun finishShare(share: SharedContent) {
        if (pendingShares.firstOrNull() === share) pendingShares = pendingShares.drop(1)
    }

    fun start() {
        if (loading || cleared || bridge != null) return
        loading = true
        failed = false
        thread(name = "LocalBridge startup") {
            val connection = try { AppLanBridge.acquire(getApplication()) } catch (_: Exception) { null }
            main.post {
                loading = false
                if (cleared) connection?.close()
                else {
                    lease = connection
                    bridge = connection?.bridge
                    failed = connection == null
                }
            }
        }
    }

    override fun onCleared() {
        cleared = true
        lease?.close()
    }
}
