package com.localbridge.app.connection

import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

internal enum class CodeProbeStatus {
    Idle, Disconnected, Waiting, NoVisibleText, NoVisibleDigits, Ambiguous, Unrecognized, Ignored, NotReady, Sending, Sent, Failed,
}

internal object VerificationCodeProbe {
    private const val durationMillis = 120_000L
    private val main = Handler(Looper.getMainLooper())
    private val mutableStatus = MutableStateFlow(CodeProbeStatus.Idle)
    val status: StateFlow<CodeProbeStatus> = mutableStatus.asStateFlow()

    // The UI and notification listener share the main thread. Transport results post back to it.
    private var connected = false
    private var active: Session? = null

    internal class Event internal constructor(internal val token: Any)

    private class Session(val bridge: LanBridge, val target: VerificationCodeTarget) {
        val token = Any()
        val startedAt = System.currentTimeMillis()
        val expiresAt = SystemClock.elapsedRealtime() + durationMillis
        var sending: Event? = null
        val timeout = Runnable { if (active === this) stop() }
        val targetChanged: () -> Unit = {
            if (bridge.verificationCodeTarget != target) {
                main.post { if (active === this) stop() }
            }
        }
    }

    fun start(deviceId: String) {
        val bridge = AppLanBridge.current() ?: return stop()
        start(bridge, deviceId)
    }

    internal fun start(bridge: LanBridge, deviceId: String) {
        stop()
        val target = bridge.verificationCodeTarget?.takeIf { it.id == deviceId } ?: return
        val session = Session(bridge, target)
        active = session
        bridge.addListener(session.targetChanged)
        if (current() == null) return
        mutableStatus.value = if (connected) CodeProbeStatus.Waiting else CodeProbeStatus.Disconnected
        main.postDelayed(session.timeout, durationMillis)
    }

    fun stop() {
        val session = active
        active = null
        if (session != null) {
            main.removeCallbacks(session.timeout)
            session.bridge.removeListener(session.targetChanged)
        }
        mutableStatus.value = CodeProbeStatus.Idle
    }

    fun listenerConnectionChanged(connected: Boolean) {
        if (this.connected == connected) return
        this.connected = connected
        val session = current() ?: return
        if (mutableStatus.value == CodeProbeStatus.Sent) return
        session.sending = null
        mutableStatus.value = if (connected) CodeProbeStatus.Waiting else CodeProbeStatus.Disconnected
    }

    fun observe(bridge: LanBridge, target: VerificationCodeTarget, timestamp: Long): Event? {
        val session = current() ?: return null
        if (!connected || session.bridge !== bridge || session.target != target || timestamp < session.startedAt) return null
        if (session.sending != null || mutableStatus.value == CodeProbeStatus.Sent) return null
        return Event(session.token)
    }

    fun report(event: Event?, result: CodeProbeStatus) {
        val session = current(event) ?: return
        val previous = mutableStatus.value
        val report = when (result) {
            CodeProbeStatus.Ignored -> previous == CodeProbeStatus.Waiting
            CodeProbeStatus.NoVisibleText, CodeProbeStatus.NoVisibleDigits, CodeProbeStatus.Ambiguous, CodeProbeStatus.Unrecognized -> when (previous) {
                CodeProbeStatus.Waiting, CodeProbeStatus.Ignored, CodeProbeStatus.NoVisibleText,
                CodeProbeStatus.NoVisibleDigits, CodeProbeStatus.Ambiguous, CodeProbeStatus.Unrecognized -> true
                else -> false
            }
            CodeProbeStatus.NotReady -> session.sending === event
            else -> false
        }
        if (report) {
            if (result == CodeProbeStatus.NotReady) session.sending = null
            mutableStatus.value = result
        }
    }

    fun beforeWrite(event: Event?): ((Boolean) -> Unit)? {
        val session = current(event) ?: return null
        if (session.sending != null || mutableStatus.value == CodeProbeStatus.Sent) return null
        session.sending = event
        mutableStatus.value = CodeProbeStatus.Sending
        return { written ->
            main.post {
                val activeSession = current(event)
                if (activeSession != null && activeSession.sending === event) {
                    activeSession.sending = null
                    mutableStatus.value = if (written) CodeProbeStatus.Sent else CodeProbeStatus.Failed
                }
            }
        }
    }

    private fun current(event: Event?): Session? = event?.let { current()?.takeIf { it.token === event.token } }

    private fun current(): Session? {
        val session = active ?: return null
        if (SystemClock.elapsedRealtime() >= session.expiresAt || session.bridge.verificationCodeTarget != session.target) {
            stop()
            return null
        }
        return session
    }
}
