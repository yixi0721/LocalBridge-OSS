package com.localbridge.app

import android.Manifest
import android.app.Activity
import android.os.SystemClock
import androidx.activity.compose.LocalActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.relocation.BringIntoViewRequester
import androidx.compose.foundation.relocation.bringIntoViewRequester
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.localbridge.app.connection.CompanionPhase
import com.localbridge.app.connection.CompanionPreview
import com.localbridge.app.connection.CompanionPreviewState
import com.localbridge.app.connection.ConnectedDevice
import com.localbridge.app.connection.VerificationCodeMode
import kotlinx.coroutines.delay

@Composable
internal fun CompanionAccessActions(
    device: ConnectedDevice, companion: CompanionPreview?, mode: VerificationCodeMode,
    access: VerificationCodeAccessUi, openAccess: () -> Unit,
) {
    val legacy = mode == VerificationCodeMode.Legacy
    if (companion == null) {
        if (legacy) CodeAccessActions(device, access, openAccess)
        else CompanionHint("此设备无法核实关联，已暂停发送")
    } else {
        val state by companion.state.collectAsState()
        val selected = state.peerId == device.id
        val showLegacy = legacy && !(selected && state.phase == CompanionPhase.RefreshingNotifications)
        if (showLegacy && (!selected || state.expiresAtElapsedMillis == null || access.granted)) {
            CodeAccessActions(device, access, openAccess)
        }
        if (selected) key(device.id, companion) {
            CompanionEnrollmentActions(device, companion, state, showLegacy, access, openAccess)
        }
    }
}

@Composable
private fun CompanionEnrollmentActions(
    device: ConnectedDevice, companion: CompanionPreview, state: CompanionPreviewState, legacy: Boolean,
    access: VerificationCodeAccessUi, openAccess: () -> Unit,
) {
    val activity = LocalActivity.current
    var feedback by rememberSaveable { mutableStateOf<String?>(null) }
    var lastDeadline by rememberSaveable { mutableStateOf<Long?>(null) }
    val deadline = state.expiresAtElapsedMillis
    LaunchedEffect(deadline) {
        val previous = lastDeadline
        lastDeadline = deadline
        if (deadline != null) feedback = null
        else if (previous != null && !state.mayDisable) {
            if (SystemClock.elapsedRealtime() >= previous) feedback = "核验已超时，请在电脑上重新开始"
            else if (feedback == null && state.phase != CompanionPhase.Failed) {
                feedback = if (legacy) "核验已取消" else "已暂停发送，请在电脑上重新核验"
            }
        }
    }
    DisposableEffect(Unit) {
        onDispose {
            if (activity?.isChangingConfigurations != true) companion.cancelEnrollment(device.id)
        }
    }

    // Keep the original request with the system result, even if a new offer has arrived.
    var pendingId by rememberSaveable { mutableStateOf<String?>(null) }
    val confirmation = rememberLauncherForActivityResult(ActivityResultContracts.StartIntentSenderForResult()) { result ->
        val requestId = pendingId
        if (requestId != null) {
            pendingId = null
            companion.onConfirmationResult(requestId, result.resultCode == Activity.RESULT_OK)
        }
    }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        feedback = if (!granted) "未获得附近设备权限，无法关联" else null
        companion.refresh()
    }
    if (legacy && deadline == null) {
        if (device.online && device.codeReady && state.supported == true) {
            var showSteps by rememberSaveable { mutableStateOf(false) }
            feedback?.let { CompanionHint(it) }
            if (showSteps) {
                CompanionHint("请在这台电脑的设备设置中点「开始蓝牙核验」，再回到这里确认关联。")
            }
            ConnectionAction(if (showSteps) "收起" else "如何关联电脑") { showSteps = !showSteps }
        }
    } else {
        CompanionPanel(device, state, access, feedback, openAccess,
            allowBluetooth = {
                feedback = null
                permission.launch(Manifest.permission.BLUETOOTH_CONNECT)
            },
            associate = {
                feedback = null
                if (pendingId == null && !companion.begin(device.id) { requestId, sender ->
                        pendingId = requestId
                        try {
                            confirmation.launch(IntentSenderRequest.Builder(sender).build())
                        } catch (failure: RuntimeException) {
                            pendingId = null
                            throw failure
                        }
                    }) {
                    feedback = "无法发起关联，请在电脑上重新核验"
                    companion.refresh()
                }
            },
            cancel = {
                feedback = null
                companion.cancelEnrollment(device.id)
            },
            disable = {
                feedback = null
                companion.disable(device.id)
            },
        )
    }
}

@Composable
internal fun CompanionPanel(
    device: ConnectedDevice, state: CompanionPreviewState, access: VerificationCodeAccessUi, feedback: String?,
    openAccess: () -> Unit, allowBluetooth: () -> Unit, associate: () -> Unit, cancel: () -> Unit, disable: () -> Unit,
) {
    val phase = state.phase
    val deadline = state.expiresAtElapsedMillis
    val pending = deadline != null
    val blocked = state.removalPending || state.verificationUnavailable
    val connected = !blocked && device.online && device.codeReady && state.supported == true
    val approved = !pending && state.mayDisable
    val region = remember { BringIntoViewRequester() }
    Column(Modifier.fillMaxWidth().bringIntoViewRequester(region), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        if (pending && connected) {
            Text("关联电脑「${device.name}」", style = MaterialTheme.typography.titleSmall)
            if (phase == CompanionPhase.PermissionNeeded || phase == CompanionPhase.Offered) {
                CompanionHint("系统可能向 LocalBridge 提供更多敏感通知。应用只处理默认短信应用的通知，只将验证码发给这台电脑。")
                CompanionHint("点「关联电脑」后，仅在关联有效时发送。取消后需重新核验。")
                if (!access.granted) CompanionHint("核验通过后，请手动授权通知访问。")
            }
        }
        val message = when {
            state.removalPending -> if (approved) "等待系统确认解除旧关联" else "本机已停用，等待系统确认解除关联"
            state.verificationUnavailable -> "暂时无法核实授权，已暂停发送"
            !device.online -> if (approved) "已关联，电脑离线" else "电脑已离线"
            state.supported == false -> "请更新电脑端以重新核验"
            state.supported == null -> "正在确认电脑连接…"
            !device.codeReady -> "请在电脑上为此手机开启验证码快捷复制"
            feedback != null && !approved -> feedback
            else -> companionStatusMessage(phase, access.granted)
        }
        CompanionHint(message)
        if (deadline != null) {
            RemainingTime(deadline)
            if (connected && (phase == CompanionPhase.PermissionNeeded || state.mayBegin)) {
                val permission = phase == CompanionPhase.PermissionNeeded
                SheetActionPair(
                    { SheetAction(if (permission) "允许附近设备" else "关联电脑", null, it,
                        onClick = if (permission) allowBluetooth else associate) },
                    { SheetAction("取消核验", null, it, SheetActionStyle.Plain, onClick = cancel) },
                )
            } else ConnectionAction("取消核验", onClick = cancel)
        } else if (approved) {
            if (connected && phase == CompanionPhase.Active && access.granted) {
                CodeAccessActions(device, access, openAccess, associated = true)
            }
            if (connected && phase == CompanionPhase.AwaitingNotificationAccess && !access.granted) {
                SheetActionPair(
                    { SheetAction("授权通知访问", null, it, onClick = openAccess) },
                    { SheetAction("解除关联", null, it, SheetActionStyle.Destructive, onClick = disable) },
                )
            } else ConnectionAction("解除关联", destructive = true, onClick = disable)
        }
    }
    if (pending || approved || blocked) LaunchedEffect(phase, blocked) { region.bringIntoView() }
}

internal fun companionStatusMessage(phase: CompanionPhase, accessGranted: Boolean = true): String = when (phase) {
    CompanionPhase.Idle -> if (accessGranted) "请在电脑的设备设置中开始蓝牙核验"
        else "请在电脑上开始蓝牙核验。关联后，再授权通知访问。"
    CompanionPhase.PermissionNeeded -> "关联需要附近设备权限"
    CompanionPhase.Offered -> "请在系统界面核对电脑的蓝牙名称"
    CompanionPhase.AwaitingConfirmation -> "等待系统确认"
    CompanionPhase.Verifying -> "正在核验电脑身份"
    CompanionPhase.AwaitingAcknowledgment -> "等待电脑确认"
    CompanionPhase.AwaitingNotificationAccess -> if (accessGranted) "正在确认通知访问权限" else "已关联，尚未授权通知访问"
    CompanionPhase.RefreshingNotifications -> "正在连接通知服务…"
    CompanionPhase.Active -> "已关联"
    CompanionPhase.Offline -> "已关联，等待电脑就绪"
    CompanionPhase.Inactive -> "关联已失效，请在电脑上重新核验"
    CompanionPhase.Failed -> "关联失败，请检查蓝牙并在电脑上重新核验"
}

@Composable
private fun RemainingTime(deadline: Long) {
    fun remaining() = ((deadline - SystemClock.elapsedRealtime() + 999) / 1_000).coerceIn(0, 60)
    var seconds by remember(deadline) { mutableStateOf(remaining()) }
    LaunchedEffect(deadline) {
        while (seconds > 0) {
            delay(1_000)
            seconds = remaining()
        }
    }
    Text("剩余 $seconds 秒", style = MaterialTheme.typography.bodySmall, color = LocalBridgeColors.current.muted)
}

@Composable
private fun CompanionHint(message: String) {
    Text(message, Modifier.semantics { liveRegion = LiveRegionMode.Polite },
        style = MaterialTheme.typography.bodySmall, color = LocalBridgeColors.current.muted)
}
