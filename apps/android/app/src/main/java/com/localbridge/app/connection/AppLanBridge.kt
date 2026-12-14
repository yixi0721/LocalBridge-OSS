package com.localbridge.app.connection

import android.content.Context
import java.io.Closeable
import java.util.concurrent.atomic.AtomicBoolean

// The activity, notification listener and background service share one identity and set of sessions.
internal object AppLanBridge {
    private var connection: LanBridge? = null
    private var clients = 0

    @Synchronized
    fun current(): LanBridge? = connection

    @Synchronized
    fun acquire(context: Context): Lease {
        val bridge = connection ?: LanBridge(context.applicationContext).also { connection = it }
        clients++
        return Lease(bridge)
    }

    @Synchronized
    fun retain(bridge: LanBridge): Lease? {
        if (connection !== bridge) return null
        clients++
        return Lease(bridge)
    }

    @Synchronized
    private fun release() {
        if (--clients != 0) return
        connection?.close()
        connection = null
    }

    class Lease(val bridge: LanBridge) : Closeable {
        private val released = AtomicBoolean()

        override fun close() {
            if (released.compareAndSet(false, true)) release()
        }
    }
}
