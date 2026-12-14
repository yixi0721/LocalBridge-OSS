package com.localbridge.app.connection

import android.app.Notification
import android.app.NotificationManager
import android.content.ComponentName
import android.content.Context
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.Process
import android.os.SystemClock
import android.provider.Telephony
import android.service.notification.NotificationListenerService
import android.service.notification.StatusBarNotification
import androidx.core.app.NotificationManagerCompat
import androidx.core.os.BundleCompat
import kotlin.concurrent.thread

internal object VerificationCodeAccess {
    private const val minimumRebindIntervalMillis = 5_000L
    private const val companionRefreshTimeoutMillis = 8_000L

    // Activity and listener lifecycle callbacks run on the main thread.
    private val main = Handler(Looper.getMainLooper())
    private val listeners = VerificationListenerRefresh<VerificationCodeListener, LanBridge>(
        post = { main.post(it) },
        scheduleTimeout = { main.postDelayed(it, companionRefreshTimeoutMillis) },
        cancelTimeout = { main.removeCallbacks(it) },
        connectionChanged = VerificationCodeProbe::listenerConnectionChanged,
    )
    private var lastRebindRequest: Long? = null

    fun component(context: Context) = ComponentName(context, VerificationCodeListener::class.java)

    fun permissionState(context: Context): Boolean? = if (Build.VERSION.SDK_INT >= 27) {
        context.getSystemService(NotificationManager::class.java)?.isNotificationListenerAccessGranted(component(context))
    } else context.packageName in NotificationManagerCompat.getEnabledListenerPackages(context)

    fun isGranted(context: Context): Boolean = runCatching { permissionState(context) }.getOrNull() == true

    fun requestRebindIfDisconnected(context: Context) {
        if (listeners.current != null || listeners.refreshPending) return
        try {
            val bridge = AppLanBridge.current()
            val legacy = bridge?.usesLegacyVerificationCodes() ?: CompanionPreview.legacyAvailable(
                context, CompanionGrantStore(CompanionGrantStore.file(context, "localbridge-devices-v1.json")),
            )
            if (!isGranted(context)) return
            if (!legacy && bridge?.companion?.mayRecoverNotificationListener() != true) return
            val now = SystemClock.elapsedRealtime()
            val lastRequest = lastRebindRequest
            if (lastRequest != null && now - lastRequest < minimumRebindIntervalMillis) return
            requestRebind(context)
        } catch (_: RuntimeException) {
            // Leave recovery to a later foreground transition if the system rejected the request.
        }
    }

    fun listenerConnected(listener: VerificationCodeListener) = listeners.connected(listener)

    fun isCurrent(binding: VerificationListenerRefresh.Binding<VerificationCodeListener>?) =
        binding != null && listeners.current === binding

    fun listenerReady(binding: VerificationListenerRefresh.Binding<VerificationCodeListener>, bridge: LanBridge) =
        listeners.ready(binding, bridge)

    fun listenerDisconnected(binding: VerificationListenerRefresh.Binding<VerificationCodeListener>?) =
        listeners.disconnected(binding)

    fun companionRefreshCandidate(context: Context): VerificationListenerRefresh.Binding<VerificationCodeListener>? =
        listeners.current?.takeIf { Build.VERSION.SDK_INT >= 35 && isGranted(context) }

    fun refreshAfterCompanionApproval(
        context: Context,
        bridge: LanBridge,
        companion: CompanionPreview,
        previous: VerificationListenerRefresh.Binding<VerificationCodeListener>?,
        approvalValid: () -> Boolean,
    ) {
        // The retiring listener may have held the last application bridge lease.
        val retained = AppLanBridge.retain(bridge) ?: return
        val started = listeners.refresh(companion, bridge, previous,
            eligible = {
                Build.VERSION.SDK_INT >= 35 && AppLanBridge.current() === bridge && isGranted(context) &&
                    runCatching(approvalValid).getOrDefault(false)
            },
            unbind = { it.listener.unbindForCompanionRefresh(it) },
            rebind = { runCatching { requestRebind(context) }.isSuccess },
            finished = {
                companion.scheduleRefresh()
                main.post { retained.close() }
            },
        )
        if (!started) retained.close()
    }

    fun isRefreshingCompanionListener(companion: CompanionPreview) = listeners.isRefreshing(companion)

    fun cancelCompanionListenerRefresh(companion: CompanionPreview) = listeners.cancel(companion)

    private fun requestRebind(context: Context) {
        lastRebindRequest = SystemClock.elapsedRealtime()
        NotificationListenerService.requestRebind(component(context))
    }

    fun smsPackage(context: Context): String? = try {
        // The manifest makes SMS apps visible. Only Telephony identifies the current default.
        Telephony.Sms.getDefaultSmsPackage(context)?.takeUnless { it.isBlank() }
    } catch (_: RuntimeException) {
        null
    }
}

internal object VerificationCodeText {
    private const val chineseLabel = "(?:验证码|校验码|登录码|动态码|安全码|一次性密码)"
    private const val englishLabel = "\\b(?:otp|(?:one[- ]time|verification|security|authentication) (?:code|password|passcode))\\b"
    private const val spaceChars = "\\s\\p{Z}\\u0085"
    private const val space = "[$spaceChars]"
    private const val number = "(?<![a-z0-9])([0-9]{4,8})(?![a-z0-9])"
    private const val horizontalSpace = " \t\u00a0\u3000"
    private const val masks = "*＊•●○×"
    private val validitySuffixes = listOf("秒内有效", "分钟内有效", "小时内有效", "天内有效")
    private const val label = "(?:$chineseLabel|$englishLabel)"
    private val afterLabel = Regex("$label[$spaceChars:：=(（\\[]*+(?:(?:是|为|is)[$spaceChars:：=]*+)?$number", RegexOption.IGNORE_CASE)
    private val beforeLabel = Regex(
        "$number[$spaceChars)）\\]]*+(?:(?:(?:是|为)(?:您的|你的)?|is$space++(?:your$space++)?(?:[a-z][a-z0-9.-]{0,20}$space++){0,2})$space*+)?$label",
        RegexOption.IGNORE_CASE,
    )
    private val visibleNumber = Regex(number, RegexOption.IGNORE_CASE)

    fun extract(text: CharSequence?): String? {
        if (text == null || text.length !in 1..4_096) return null
        return candidates(text).singleOrNull()
    }

    fun diagnoseFailure(text: CharSequence): CodeProbeStatus {
        if (text.length !in 1..4_096) return CodeProbeStatus.Unrecognized
        if (candidates(text).drop(1).any()) return CodeProbeStatus.Ambiguous
        return if (visibleNumber.findAll(text).any { independent(text, it) }) CodeProbeStatus.Unrecognized
        else CodeProbeStatus.NoVisibleDigits
    }

    private fun candidates(text: CharSequence): Sequence<String> =
        (afterLabel.findAll(text) + beforeLabel.findAll(text))
            .filter { independent(text, it) }.map { it.groupValues[1] }.distinct()

    private fun independent(text: CharSequence, match: MatchResult): Boolean {
        val range = checkNotNull(match.groups[1]).range
        return !touchesFragment(text, range.first - 1, -1) && !touchesFragment(text, range.last + 1, 1)
    }

    private fun touchesFragment(text: CharSequence, outside: Int, direction: Int): Boolean {
        var index = outside
        while (text.getOrNull(index)?.let { it in horizontalSpace } == true) index += direction
        val hyphen = text.getOrNull(index)?.let { it in "-－‐–" } == true
        if (hyphen) {
            index += direction
            while (text.getOrNull(index)?.let { it in horizontalSpace } == true) index += direction
        }
        val adjacent = text.getOrNull(index) ?: return false
        if (adjacent in masks) return true
        if (!adjacent.isDigit()) return false
        // A space followed by an explicit validity period still separates the code and the duration.
        if (direction > 0 && !hyphen && index != outside) {
            var end = index
            while (text.getOrNull(end)?.isDigit() == true) end++
            if (validitySuffixes.any { text.startsWith(it, end) }) return false
        }
        return true
    }
}

class VerificationCodeListener : NotificationListenerService() {
    private val main = Handler(Looper.getMainLooper())
    private val seen = linkedMapOf<Int, Long>()
    private var binding: VerificationListenerRefresh.Binding<VerificationCodeListener>? = null
    private var lease: AppLanBridge.Lease? = null
    private var connectedAt = 0L
    @Volatile private var generation = 0L

    override fun onListenerConnected() {
        disconnect()
        if (!VerificationCodeAccess.isGranted(this)) return
        connectedAt = System.currentTimeMillis()
        val bound = VerificationCodeAccess.listenerConnected(this)
        binding = bound
        AppLanBridge.current()?.companion?.onNotificationAccessChanged()
        val current = generation
        thread(name = "LocalBridge notification connection") {
            val connection = runCatching { AppLanBridge.acquire(applicationContext) }.getOrNull()
            main.post {
                if (connection == null) return@post
                if (current == generation && VerificationCodeAccess.isCurrent(bound) && VerificationCodeAccess.isGranted(this)) {
                    lease = connection
                    VerificationCodeAccess.listenerReady(bound, connection.bridge)
                } else connection.close()
            }
        }
    }

    override fun onNotificationPosted(post: StatusBarNotification) {
        if (!VerificationCodeAccess.isCurrent(binding)) return
        val bridge = lease?.bridge ?: return
        val target = bridge.verificationCodeTarget ?: return
        val sourcePackage = post.packageName
        if (post.user != Process.myUserHandle() || !canReadCodeFrom(sourcePackage)) return
        val posted = post.postTime
        val access = bridge.verificationCodeAccessAt(posted) ?: return
        val notification = post.notification
        fun ignored() = VerificationCodeProbe.report(VerificationCodeProbe.observe(bridge, target, posted), CodeProbeStatus.Ignored)
        if (notification.flags and (Notification.FLAG_GROUP_SUMMARY or Notification.FLAG_ONGOING_EVENT) != 0) return ignored()

        val current = generation
        val extras = notification.extras
        val latest = runCatching {
            val last = extras?.let { BundleCompat.getParcelableArray(it, Notification.EXTRA_MESSAGES, android.os.Bundle::class.java) }
                ?.lastOrNull()
            last?.let { Notification.MessagingStyle.Message.getMessagesFromBundleArray(arrayOf(it)).singleOrNull() }
        }.getOrNull()
        val timestamp = latest?.timestamp ?: notification.`when`.takeIf { it > 0 } ?: posted
        val sourceTimestamp = minOf(posted, timestamp)
        val now = System.currentTimeMillis()
        if (sourceTimestamp < connectedAt || now - timestamp !in -2_000L..30_000L ||
            !bridge.stillAllowsVerificationCode(access, sourceTimestamp)) return ignored()
        val key = post.key.hashCode()
        if (timestamp <= (seen[key] ?: 0)) return ignored()
        seen.remove(key)
        seen[key] = timestamp
        if (seen.size > 64) seen.remove(seen.keys.first())

        val event = VerificationCodeProbe.observe(bridge, target, sourceTimestamp)
        val text = runCatching {
            when {
                latest != null -> latest.text
                extras == null || extras.containsKey(Notification.EXTRA_MESSAGES) -> null
                else -> extras.getCharSequence(Notification.EXTRA_TEXT)
            }
        }.getOrNull()
        if (text.isNullOrBlank()) return VerificationCodeProbe.report(event, CodeProbeStatus.NoVisibleText)
        val value = VerificationCodeText.extract(text)
        if (value == null) {
            if (event != null) VerificationCodeProbe.report(event, VerificationCodeText.diagnoseFailure(text))
            return
        }
        val writeFinished = VerificationCodeProbe.beforeWrite(event)
        val queued = bridge.sendVerificationCode(value, timestamp, target, writeFinished, access) {
            current == generation && canReadCodeFrom(sourcePackage)
        }
        if (!queued) VerificationCodeProbe.report(event, CodeProbeStatus.NotReady)
    }

    private fun canReadCodeFrom(packageName: String): Boolean =
        VerificationCodeAccess.isGranted(this) && packageName == VerificationCodeAccess.smsPackage(this)

    internal fun unbindForCompanionRefresh(expected: VerificationListenerRefresh.Binding<VerificationCodeListener>): Boolean {
        if (binding !== expected) return false
        if (runCatching { requestUnbind() }.isFailure) return false
        disconnect()
        return true
    }

    override fun onListenerDisconnected() = disconnect()

    override fun onDestroy() {
        disconnect()
        super.onDestroy()
    }

    private fun disconnect() {
        val previous = binding
        binding = null
        generation++
        seen.clear()
        val connection = lease
        lease = null
        VerificationCodeAccess.listenerDisconnected(previous)
        connection?.bridge?.companion?.onNotificationAccessChanged()
        connection?.close()
    }
}
