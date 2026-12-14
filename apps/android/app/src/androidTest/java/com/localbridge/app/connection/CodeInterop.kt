package com.localbridge.app.connection

import android.content.Context
import android.os.SystemClock
import java.io.File

internal fun runCodeInterop(
    context: Context,
    profile: String,
    bridge: LanBridge,
    reopen: () -> LanBridge,
    first: String,
    second: String,
    pairFirst: () -> Unit,
    pairSecond: () -> Unit,
    onMain: (Runnable) -> Unit,
    step: (String) -> Unit,
    waitFor: (Long, () -> Boolean) -> Unit,
): String {
    val firstCode = "82736491"
    val secondCode = "93758421"
    val discarded = "81947526"
    step("synthetic notification text")
    check(VerificationCodeText.extract("【合成测试】验证码为 $firstCode，五分钟内有效。") == firstCode)
    check(VerificationCodeText.extract("$secondCode is your Example verification code.") == secondCode)
    check(VerificationCodeText.extract("Your OTP: ••••••") == null)
    check(VerificationCodeText.extract("订单编号 $discarded") == null)
    check(VerificationCodeText.extract("验证码 $firstCode，动态码 $secondCode") == null)
    check(VerificationCodeText.extract("验证码 123456789") == null)

    step("initial code authorization")
    pairFirst()
    pairSecond()
    var active = bridge
    fun peer(id: String) = active.snapshot.devices.firstOrNull { it.id == id }
    fun signal(id: String, action: String) { check(active.sendText(id, "code-test/$action") != null) }
    fun received(id: String) = active.texts.snapshot.any { it.incoming && it.peer == id && it.text == "code-test/received" }
    waitFor(12_000) { active.snapshot.devices.count { it.textReady } == 2 }
    check(active.snapshot.devices.none { it.permissions.codes || it.codeReady })
    check(active.backgroundComputerName == active.snapshot.devices.first().name)
    check(!active.sendVerificationCode(discarded))
    check(active.setPermissions(first, checkNotNull(peer(first)).permissions.copy(codes = true)))
    check(active.backgroundComputerName == peer(first)?.name)
    check(!active.sendVerificationCode(discarded))
    signal(first, "allow")
    signal(second, "allow")
    waitFor(12_000) { active.snapshot.devices.count { it.codeReady } == 2 }

    val probe = VerificationCodeProbe
    fun event() = checkNotNull(probe.observe(active, checkNotNull(active.verificationCodeTarget), System.currentTimeMillis()))
    step("opt-in probe follows listener and ignores stale results")
    onMain {
        probe.listenerConnectionChanged(false)
        probe.start(active, second)
        check(probe.status.value == CodeProbeStatus.Idle)
        probe.start(active, first)
        check(probe.status.value == CodeProbeStatus.Disconnected)
        probe.listenerConnectionChanged(true)
        check(probe.status.value == CodeProbeStatus.Waiting)
        probe.report(null, CodeProbeStatus.NoVisibleText)
        check(probe.beforeWrite(null) == null && probe.status.value == CodeProbeStatus.Waiting)
        val stale = checkNotNull(probe.beforeWrite(event()))
        probe.stop()
        check(probe.status.value == CodeProbeStatus.Idle)
        probe.start(active, first)
        stale(true)
    }
    onMain { check(probe.status.value == CodeProbeStatus.Waiting) }

    step("probe reports actual write to designated computer independent of text target")
    signal(second, "other-send-target")
    onMain {
        val observation = event()
        probe.report(observation, CodeProbeStatus.NoVisibleText)
        probe.report(observation, CodeProbeStatus.Ignored)
        check(probe.status.value == CodeProbeStatus.NoVisibleText)
        val completion = checkNotNull(probe.beforeWrite(observation))
        check(probe.status.value == CodeProbeStatus.Sending)
        check(active.sendVerificationCode(firstCode, onWriteFinished = completion))
    }
    waitFor(12_000) { probe.status.value == CodeProbeStatus.Sent }
    waitFor(12_000) { received(first) }
    check(!received(second))

    step("offline drops without changing target or replaying")
    signal(second, "offline-a")
    waitFor(12_000) { peer(first)?.online == false && peer(second)?.codeReady == true }
    check(active.backgroundComputerName == null)
    check(!active.sendVerificationCode(discarded))
    signal(second, "reconnect-a")
    waitFor(20_000) { peer(first)?.codeReady == true }

    step("target switch and persisted selection")
    check(active.setPermissions(second, checkNotNull(peer(second)).permissions.copy(codes = true)))
    waitFor(12_000) { probe.status.value == CodeProbeStatus.Idle }
    check(active.snapshot.devices.single { it.permissions.codes }.id == second)
    check(active.backgroundComputerName == peer(second)?.name)
    active.close()
    active = reopen()
    waitFor(15_000) { active.snapshot.devices.count { it.codeReady && it.textReady } == 2 }
    check(active.snapshot.devices.single { it.permissions.codes }.id == second)
    check(active.sendVerificationCode(secondCode))
    waitFor(12_000) { received(second) }

    step("access withdrawal and unpair")
    onMain {
        probe.start(active, second)
        val completion = checkNotNull(probe.beforeWrite(event()))
        check(active.sendVerificationCode(discarded, onWriteFinished = completion) { false })
    }
    waitFor(12_000) { probe.status.value == CodeProbeStatus.Failed }
    onMain { probe.stop() }
    signal(second, "revoke")
    waitFor(12_000) { peer(second)?.codeReady == false }
    check(!active.sendVerificationCode(discarded))
    check(active.setPermissions(first, checkNotNull(peer(first)).permissions.copy(codes = true)))
    check(active.unpair(first))
    check(!active.hasVerificationCodeTarget && !active.sendVerificationCode(discarded))
    check(active.files.history.isEmpty() && active.texts.snapshot.none { it.text == firstCode || it.text == secondCode })
    val persisted = File(context.noBackupFilesDir, "$profile-texts")
    check(persisted.walkTopDown().filter { it.isFile }.none { file ->
        val payload = file.readText()
        payload.contains(firstCode) || payload.contains(secondCode) || payload.contains(discarded)
    })
    signal(second, "done")
    SystemClock.sleep(650)
    return "CODE_SOURCE_PERMISSION_SINGLE_TARGET_OFFLINE_REVOKE_AND_HISTORY PASS"
}
