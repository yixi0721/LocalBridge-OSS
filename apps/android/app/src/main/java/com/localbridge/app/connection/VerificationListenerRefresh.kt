package com.localbridge.app.connection

/** Main-thread handoff from companion approval to a listener with a usable bridge lease. */
internal class VerificationListenerRefresh<T : Any, C : Any>(
    private val post: (Runnable) -> Unit,
    private val scheduleTimeout: (Runnable) -> Unit,
    private val cancelTimeout: (Runnable) -> Unit,
    private val connectionChanged: (Boolean) -> Unit,
) {
    internal class Binding<T : Any>(val listener: T)

    private inner class Refresh(
        val owner: Any,
        val bridge: C,
        val eligible: () -> Boolean,
        val finished: () -> Unit,
    ) {
        val timeout = Runnable { finish(this) }
    }

    var current: Binding<T>? = null
        private set
    private var readyBridge: C? = null
    private var pending: Refresh? = null
    val refreshPending: Boolean get() = pending != null

    fun connected(listener: T): Binding<T> = Binding(listener).also {
        val wasReady = readyBridge != null
        current = it
        readyBridge = null
        if (wasReady) connectionChanged(false)
    }

    fun ready(binding: Binding<T>, bridge: C) {
        if (current !== binding) return
        readyBridge = bridge
        connectionChanged(true)
        pending?.let { if (!it.eligible() || it.bridge === bridge) finish(it) }
    }

    fun disconnected(binding: Binding<T>?) {
        if (binding == null || current !== binding) return
        current = null
        if (readyBridge != null) {
            readyBridge = null
            connectionChanged(false)
        }
    }

    fun isRefreshing(owner: Any): Boolean {
        val active = pending?.takeIf { it.owner === owner } ?: return false
        if (!active.eligible()) finish(active)
        return pending === active
    }

    fun cancel(owner: Any) {
        pending?.takeIf { it.owner === owner }?.let(::finish)
    }

    fun refresh(
        owner: Any,
        bridge: C,
        previous: Binding<T>?,
        eligible: () -> Boolean,
        unbind: (Binding<T>) -> Boolean,
        rebind: () -> Boolean,
        finished: () -> Unit,
    ): Boolean {
        if (!eligible()) return false
        pending?.let {
            if (it.eligible()) return false
            finish(it)
        }
        if (current !== previous && readyBridge === bridge) return false
        val active = Refresh(owner, bridge, eligible, finished)
        pending = active
        scheduleTimeout(active.timeout)
        if (previous != null && current === previous) {
            if (!unbind(previous)) {
                finish(active)
                return true
            }
            disconnected(previous)
        }
        post(Runnable {
            if (pending !== active) return@Runnable
            if (!active.eligible() || (current == null && !rebind())) finish(active)
        })
        return true
    }

    private fun finish(active: Refresh) {
        if (pending !== active) return
        pending = null
        cancelTimeout(active.timeout)
        active.finished()
    }
}
