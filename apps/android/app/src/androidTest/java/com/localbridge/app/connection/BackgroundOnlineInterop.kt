package com.localbridge.app.connection

import android.app.ActivityManager
import android.app.Instrumentation
import android.content.Intent
import android.os.PowerManager
import com.localbridge.app.MainActivity

internal fun verifyBackgroundOnline(
    test: Instrumentation,
    step: (String) -> Unit,
    waitFor: (() -> Boolean) -> Unit,
) {
    val context = test.targetContext
    val activityManager = context.getSystemService(ActivityManager::class.java)
    @Suppress("DEPRECATION")
    fun serviceIsForeground(): Boolean = activityManager.getRunningServices(Int.MAX_VALUE).any {
        it.service.className == BackgroundOnlineService::class.java.name && it.foreground
    }

    step("clean app with background online disabled")
    check(!BackgroundOnline.isEnabled(context) && !VerificationCodeAccess.isGranted(context))
    val activity = test.startActivitySync(Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
    try {
        waitFor { AppLanBridge.current() != null }
        val bridge = checkNotNull(AppLanBridge.current())
        check(!serviceIsForeground())

        step("cancel a pending start without releasing the activity lease")
        test.runOnMainSync {
            BackgroundOnline.setEnabled(activity, true)
            BackgroundOnline.setEnabled(activity, false)
        }
        waitFor { BackgroundOnline.state.value.status == BackgroundOnlineStatus.Stopped && !serviceIsForeground() }
        check(AppLanBridge.current() === bridge)

        step("keep the same application bridge after the activity finishes")
        test.runOnMainSync { BackgroundOnline.setEnabled(activity, true) }
        waitFor { BackgroundOnline.state.value.status == BackgroundOnlineStatus.Running && serviceIsForeground() }
        test.runOnMainSync { activity.finish() }
        waitFor { activity.isDestroyed }
        step("foreground service owns the bridge after activity destruction")
        check(BackgroundOnline.isEnabled(context))
        check(AppLanBridge.current() === bridge && serviceIsForeground())

        step("stop through the service action and release its lease")
        test.runOnMainSync {
            context.startService(Intent(context, BackgroundOnlineService::class.java)
                .setAction(BackgroundOnlineService.StopAction))
        }
        waitFor { !serviceIsForeground() && AppLanBridge.current() == null }
        check(!BackgroundOnline.isEnabled(context) && !BackgroundOnline.state.value.enabled)
    } finally {
        test.runOnMainSync {
            BackgroundOnline.setEnabled(context, false)
            activity.finish()
        }
    }
}

internal fun verifyBackgroundOutbound(
    test: Instrumentation,
    step: (String) -> Unit,
    waitFor: (() -> Boolean) -> Unit,
) {
    val context = test.targetContext
    val power = context.getSystemService(PowerManager::class.java)
    val activity = test.startActivitySync(Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
    try {
        step("resume the paired foreground service")
        check(BackgroundOnline.isEnabled(context))
        waitFor { BackgroundOnline.state.value.status == BackgroundOnlineStatus.Running }
        val bridge = checkNotNull(AppLanBridge.current())
        waitFor { bridge.snapshot.devices.singleOrNull()?.textReady == true }

        step("destroy the activity and send on the service-owned session with the screen off")
        test.runOnMainSync { activity.finish() }
        waitFor { activity.isDestroyed }
        test.uiAutomation.executeShellCommand("input keyevent KEYCODE_SLEEP").close()
        waitFor { !power.isInteractive }
        check(AppLanBridge.current() === bridge)
        val peer = bridge.snapshot.devices.single().id
        val text = checkNotNull(bridge.sendText(peer, "LocalBridge background QA from Android"))
        val content = ByteArray(48 * 1024) { (it * 31).toByte() }
        val file = checkNotNull(bridge.sendFiles(peer) {
            listOf(TransferSource("android-background.bin", open = { content.inputStream() }))
        })
        step("receive both acknowledgements from Windows without waking the activity")
        waitFor {
            bridge.texts.snapshot.any { it.id == text && it.phase == TransferPhase.Completed } &&
                bridge.files.snapshot.any { it.id == file && it.phase == TransferPhase.Completed }
        }
        check(!power.isInteractive)
    } finally {
        test.runOnMainSync { activity.finish() }
        test.uiAutomation.executeShellCommand("input keyevent KEYCODE_WAKEUP").close()
    }
}
