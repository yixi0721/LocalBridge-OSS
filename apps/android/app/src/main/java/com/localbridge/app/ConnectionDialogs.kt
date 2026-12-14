package com.localbridge.app

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.relocation.BringIntoViewRequester
import androidx.compose.foundation.relocation.bringIntoViewRequester
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.localbridge.app.connection.BridgeSnapshot
import com.localbridge.app.connection.CodeProbeStatus
import com.localbridge.app.connection.ConnectedDevice
import com.localbridge.app.connection.DevicePermissions
import com.localbridge.app.connection.LanBridge
import com.localbridge.app.connection.NearbyDevice
import com.localbridge.app.connection.PairingPrompt
import com.localbridge.app.connection.VerificationCodeProbe

@Composable
internal fun NearbyDevicesDialog(
    state: BridgeSnapshot?,
    ready: Boolean,
    failed: Boolean,
    scannerIssue: String?,
    onScan: () -> Unit,
    onRetry: () -> Unit,
    onSelect: (String) -> Unit,
    onDismiss: () -> Unit,
) {
    val colors = LocalBridgeColors.current
    val pairing = state?.pairing == true
    val invitation = state?.invitation
    val nearby = state?.nearby.orEmpty().filter { it.id != invitation?.id }
    val message = scannerIssue ?: when (state?.issue) {
        "invalidQr" -> "二维码无效。"
        "unreachable" -> "无法连接，请确认两台设备在同一局域网。"
        "identity" -> "设备身份校验失败。"
        "unavailable" -> "请在电脑上打开添加设备。"
        "pairEnded" -> "配对已结束。"
        "storage" -> "无法保存配对。"
        else -> null
    }
    AlertDialog(
        onDismissRequest = onDismiss,
        shape = RoundedCornerShape(24.dp), containerColor = colors.rail,
        title = { Text("添加设备") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                when {
                    pairing -> Row(horizontalArrangement = Arrangement.spacedBy(10.dp), verticalAlignment = Alignment.CenterVertically) {
                        CircularProgressIndicator(Modifier.size(18.dp), strokeWidth = 2.dp)
                        Text("正在配对…")
                    }
                    failed -> Text("设备连接不可用。")
                    !ready -> Text("正在启动连接…")
                    else -> {
                        if (message != null) Text(message, color = colors.muted)
                        if (invitation == null && nearby.isEmpty()) Text("暂无附近设备", color = colors.muted)
                        if (invitation != null || nearby.isNotEmpty()) {
                            Column(Modifier.heightIn(max = 240.dp).verticalScroll(rememberScrollState()),
                                verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                if (invitation != null) NearbyRow(invitation, invited = true, onSelect)
                                nearby.forEach { NearbyRow(it, invited = false, onSelect) }
                            }
                        }
                    }
                }
            }
        },
        confirmButton = {
            if (failed) ConnectionAction("重试", onClick = onRetry)
            else if (ready && !pairing) ConnectionAction("扫一扫", onClick = onScan)
        },
        dismissButton = { ConnectionAction(if (pairing) "取消" else "关闭", onClick = onDismiss) },
    )
}

@Composable
private fun NearbyRow(device: NearbyDevice, invited: Boolean, select: (String) -> Unit) {
    val colors = LocalBridgeColors.current
    Row(Modifier.fillMaxWidth().testTag("nearby-${device.id}").clip(RoundedCornerShape(12.dp))
        .clickable(role = Role.Button) { select(device.id) }.padding(vertical = 7.dp, horizontal = 4.dp),
        horizontalArrangement = Arrangement.spacedBy(10.dp), verticalAlignment = Alignment.CenterVertically) {
        IconTile(Glyph.Monitor, strong = invited)
        Column(Modifier.weight(1f)) {
            Text(device.name, style = MaterialTheme.typography.titleMedium)
            if (invited) Text("配对邀请", color = colors.accentInk, style = MaterialTheme.typography.labelMedium)
        }
    }
}

@Composable
internal fun PairingConfirmation(prompt: PairingPrompt, respond: (Boolean) -> Unit) {
    val colors = LocalBridgeColors.current
    AlertDialog(
        onDismissRequest = { respond(false) },
        shape = RoundedCornerShape(24.dp), containerColor = colors.rail,
        title = { Text("确认配对") },
        text = {
            Column(Modifier.fillMaxWidth(), horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text(prompt.name, textAlign = TextAlign.Center, style = MaterialTheme.typography.titleMedium)
                Text(prompt.code, Modifier.testTag("pairing-digits"), color = colors.accentInk, fontFamily = FontFamily.Monospace,
                    fontSize = 33.sp, letterSpacing = 4.sp, textAlign = TextAlign.Center)
                Text("与电脑显示的数字一致时确认。", color = colors.muted, textAlign = TextAlign.Center)
            }
        },
        confirmButton = { ConnectionAction("数字一致") { respond(true) } },
        dismissButton = { ConnectionAction("拒绝") { respond(false) } },
    )
}

@Composable
internal fun DeviceSettingsDialog(device: ConnectedDevice, bridge: LanBridge, storageFailed: Boolean,
    codeAccess: VerificationCodeAccessUi, openCodeAccess: () -> Boolean, onUnpair: () -> Unit, onDismiss: () -> Unit) {
    val colors = LocalBridgeColors.current
    var name by rememberSaveable(device.id) { mutableStateOf(device.name) }
    var accessFailed by rememberSaveable(device.id) { mutableStateOf(false) }
    fun permission(change: (DevicePermissions) -> DevicePermissions) {
        val current = bridge.snapshot.devices.firstOrNull { it.id == device.id } ?: return
        bridge.setPermissions(device.id, change(current.permissions))
    }
    BridgeSheet("设备设置", Glyph.Monitor, onDismiss) {
        val focus = LocalFocusManager.current
        val canSave = name.isNotBlank() && name.trim() != device.name
        fun saveName() {
            if (canSave && bridge.rename(device.id, name)) focus.clearFocus()
        }
        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            OutlinedTextField(name, { if (it.length <= 40) name = it }, Modifier.weight(1f).testTag("device-name"),
                shape = RoundedCornerShape(16.dp), colors = sheetFieldColors(),
                label = { Text("设备名称") }, singleLine = true,
                keyboardOptions = KeyboardOptions(imeAction = ImeAction.Done),
                keyboardActions = KeyboardActions(onDone = { if (canSave) saveName() else focus.clearFocus() }))
            SheetAction("保存", null, Modifier.padding(top = 8.dp), enabled = canSave, onClick = ::saveName)
        }
        Card {
            BridgeSwitchRow("文件与照片", Glyph.File, device.permissions.files) { enabled ->
                permission { it.copy(files = enabled) }
            }
            HorizontalDivider(Modifier.padding(start = 50.dp), color = colors.edge)
            BridgeSwitchRow("自动接收", Glyph.Receive, device.permissions.autoReceive) { enabled ->
                permission { it.copy(autoReceive = enabled) }
            }
            HorizontalDivider(Modifier.padding(start = 50.dp), color = colors.edge)
            BridgeSwitchRow("文本与链接", Glyph.Text, device.permissions.text) { enabled ->
                permission { it.copy(text = enabled) }
            }
        }
        Card {
            BridgeSwitchRow("验证码接收电脑", Glyph.Code, device.permissions.codes) { enabled ->
                accessFailed = false
                permission { it.copy(codes = enabled) }
            }
            if (device.permissions.codes) {
                HorizontalDivider(Modifier.padding(horizontal = 16.dp), color = colors.edge)
                Column(Modifier.padding(start = 16.dp, end = 16.dp, top = 12.dp, bottom = 6.dp)) {
                    val mode by bridge.verificationCodeMode.collectAsState()
                    CompanionAccessActions(device, bridge.companion, mode, codeAccess) { accessFailed = !openCodeAccess() }
                    if (accessFailed) Text("无法打开通知访问设置。", color = MaterialTheme.colorScheme.error)
                }
            }
        }
        if (storageFailed) Text("无法保存设备设置。", color = MaterialTheme.colorScheme.error)
        SheetAction("解除配对", null, Modifier.fillMaxWidth(), SheetActionStyle.Destructive, onClick = onUnpair)
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun CodeAccessActions(device: ConnectedDevice, access: VerificationCodeAccessUi,
    openAccess: () -> Unit, associated: Boolean = false) {
    val hint = when {
        !access.granted -> "用于读取默认短信应用的验证码通知"
        !access.hasSmsSource -> "未识别到默认短信应用"
        !device.online -> "电脑已离线"
        !device.codeReady -> "请在电脑上为此手机开启验证码权限"
        else -> null
    }
    val ready = hint == null
    if (ready) {
        DisposableEffect(device.id) {
            onDispose { VerificationCodeProbe.stop() }
        }
    }
    val status by VerificationCodeProbe.status.collectAsState()
    val active = ready && status != CodeProbeStatus.Idle
    val region = remember { BringIntoViewRequester() }
    Column(Modifier.fillMaxWidth().bringIntoViewRequester(region)) {
        val message = hint ?: codeProbeMessage(status, associated)
        if (message != null) {
            Text(message, Modifier.semantics { liveRegion = LiveRegionMode.Polite },
                style = MaterialTheme.typography.bodySmall, color = LocalBridgeColors.current.muted)
        }
        FlowRow(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
            ConnectionAction(if (access.granted) "通知访问设置" else "授权通知访问", onClick = openAccess)
            if (access.granted && access.hasSmsSource) {
                ConnectionAction(if (active) "重试" else "检测接收", enabled = ready) {
                    VerificationCodeProbe.start(device.id)
                }
                if (active) ConnectionAction("停止", onClick = { VerificationCodeProbe.stop() })
            }
        }
    }
    if (active) LaunchedEffect(status) { region.bringIntoView() }
}

internal fun codeProbeMessage(status: CodeProbeStatus, associated: Boolean): String? {
    fun recognitionIssue(message: String) =
        if (associated) "$message\n若仍无法接收验证码，请重启手机后重试。" else message
    return when (status) {
        CodeProbeStatus.Idle -> null
        CodeProbeStatus.Disconnected -> if (associated) recognitionIssue("通知监听未连接，请稍后重试") else "监听未连接，请重新开启通知访问"
        CodeProbeStatus.Waiting -> "等待新短信通知…"
        CodeProbeStatus.NoVisibleText -> recognitionIssue("短信通知没有可读内容")
        CodeProbeStatus.NoVisibleDigits -> recognitionIssue("通知中没有完整的验证码数字")
        CodeProbeStatus.Ambiguous -> "检测到多个验证码，未发送"
        CodeProbeStatus.Unrecognized -> recognitionIssue("未识别出明确的验证码")
        CodeProbeStatus.Ignored -> "已略过本次通知"
        CodeProbeStatus.NotReady -> "电脑未就绪"
        CodeProbeStatus.Sending -> "正在发送…"
        CodeProbeStatus.Sent -> "手机已发出"
        CodeProbeStatus.Failed -> "发送失败"
    }
}

@Composable
internal fun UnpairDialog(device: ConnectedDevice, bridge: LanBridge, onSuccess: () -> Unit, onDismiss: () -> Unit) {
    var failed by rememberSaveable { mutableStateOf(false) }
    AlertDialog(
        onDismissRequest = onDismiss,
        shape = RoundedCornerShape(24.dp), containerColor = LocalBridgeColors.current.rail,
        title = { Text("解除配对") },
        text = { Text(if (failed) "无法保存设备变更。" else "解除与 ${device.name} 的配对？") },
        confirmButton = { ConnectionAction("解除配对", destructive = true) {
            if (bridge.unpair(device.id)) onSuccess() else failed = true
        } },
        dismissButton = { ConnectionAction("取消", onClick = onDismiss) },
    )
}

@Composable
internal fun ConnectionAction(label: String, enabled: Boolean = true, destructive: Boolean = false, onClick: () -> Unit) {
    val color = if (destructive) MaterialTheme.colorScheme.error else LocalBridgeColors.current.accentInk
    TextButton(onClick = onClick, enabled = enabled, colors = ButtonDefaults.textButtonColors(contentColor = color)) { Text(label) }
}
