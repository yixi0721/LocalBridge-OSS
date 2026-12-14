package com.localbridge.app

import android.os.Build
import android.os.Handler
import android.os.Looper
import android.widget.Toast
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.ExperimentalComposeUiApi
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.blur
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.graphics.layer.GraphicsLayer
import androidx.compose.ui.graphics.layer.drawLayer
import androidx.compose.ui.graphics.rememberGraphicsLayer
import androidx.compose.ui.graphics.drawscope.translate
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.testTagsAsResourceId
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.google.zxing.client.android.Intents
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import com.localbridge.app.connection.BridgeSnapshot
import com.localbridge.app.connection.LanBridge
import com.localbridge.app.connection.TransferPhase
import java.util.UUID

private enum class BridgePage(val label: String, val glyph: Glyph) {
    Home("首页", Glyph.Home), Transfers("传输", Glyph.Transfer),
    Devices("设备", Glyph.Devices), Settings("设置", Glyph.Settings)
}

private enum class DialogKind { Pair, Scan, Reconnect, Send, SendText, Device, Unpair, ClearHistory }

@Composable
@OptIn(ExperimentalComposeUiApi::class)
internal fun BridgeApp(
    theme: ThemeMode,
    preview: Boolean,
    bridge: LanBridge?,
    connectionFailed: Boolean,
    retryConnection: () -> Unit,
    verificationCodeAccess: VerificationCodeAccessUi,
    openVerificationCodeAccess: () -> Boolean,
    backgroundOnline: BackgroundOnlineSettingsUi?,
    share: SharedContent?,
    finishShare: (SharedContent) -> Unit,
    setTheme: (ThemeMode) -> Unit,
) {
    var page by rememberSaveable { mutableStateOf(BridgePage.Home) }
    var scenario by rememberSaveable { mutableStateOf(HomeScenario.Unpaired) }
    var selected by rememberSaveable { mutableStateOf<String?>(null) }
    var completed by rememberSaveable { mutableStateOf<String?>(null) }
    var completedTarget by rememberSaveable { mutableStateOf("") }
    var dialog by rememberSaveable { mutableStateOf<DialogKind?>(null) }
    var dialogTitle by rememberSaveable { mutableStateOf("") }
    var deviceId by rememberSaveable { mutableStateOf<String?>(null) }
    var responded by rememberSaveable { mutableStateOf<String?>(null) }
    var wasPairing by rememberSaveable { mutableStateOf(false) }
    var scannerIssue by rememberSaveable { mutableStateOf<String?>(null) }
    var composeTarget by rememberSaveable { mutableStateOf<String?>(null) }
    var historyFilter by rememberSaveable { mutableStateOf(HistoryFilter.All) }
    var historyKey by rememberSaveable { mutableStateOf<String?>(null) }
    var dismissedReceives by remember(bridge) { mutableStateOf(emptySet<UUID>()) }
    val state = connectionSnapshot(bridge)
    val devices = if (preview) scenario.devices() else state?.devices.orEmpty().map { BridgeDevice(it.name, it.online, it.id) }
    val visiblePrompt = state?.prompt?.takeUnless { it.requestId == responded }
    val online = devices.filter { it.online }
    val target = if (preview) selected else online.singleOrNull()?.id ?: selected?.takeIf { id -> online.any { it.id == id } }
    val currentDevice = state?.devices?.firstOrNull { it.id == deviceId }
    val transfer = when {
        completed != null -> BridgeTransfer(completed.orEmpty(), "$completedTarget · 发送", true)
        scenario == HomeScenario.Transferring -> BridgeTransfer("示例照片.jpg", "演示电脑 · 正在发送", false)
        else -> null
    }
    val colors = LocalBridgeColors.current
    val context = LocalContext.current
    val fileState = fileTransferSnapshot(bridge?.files)
    val fileItems = fileState.snapshot
    val activeFiles = remember(fileItems) { fileItems.filter { !isFinished(it.phase) } }
    val textItems = textTransferSnapshot(bridge?.texts)
    val pending = remember(textItems) { textItems.filter { it.active }.map { HistoryEntry.Message(it) } }
    val history = remember(fileState.history, textItems) {
        (fileState.history.map { HistoryEntry.Files(it) } + textItems.filterNot { it.active }.map { HistoryEntry.Message(it) })
            .sortedByDescending { it.time }
    }
    val detail = pending.firstOrNull { it.key == historyKey } ?: history.firstOrNull { it.key == historyKey }
    val canSendText = state?.devices?.any { it.id == target && it.textReady } == true
    val fileActions = fileTransferActions(bridge) {
        dialog = null
        historyFilter = HistoryFilter.Sent
        page = BridgePage.Transfers
    }
    val filePrompt = fileItems.firstOrNull { item ->
        item.incoming && item.phase == TransferPhase.AwaitingApproval && item.id !in dismissedReceives &&
            online.any { it.id == item.peer }
    }?.takeIf { dialog == null && detail == null && visiblePrompt == null && share == null && !fileActions.pickerOpen }
    val scanner = rememberLauncherForActivityResult(ScanContract()) { result ->
        val contents = result.contents
        if (contents != null) bridge?.pairFromQr(contents)
        else if (result.originalIntent?.getBooleanExtra(Intents.Scan.MISSING_CAMERA_PERMISSION, false) == true)
            scannerIssue = "请允许相机权限，或选择附近设备。"
    }
    fun openDialog(kind: DialogKind, title: String) {
        dialogTitle = title
        dialog = kind
    }

    fun addDevice() {
        scannerIssue = null
        openDialog(DialogKind.Pair, "添加设备")
    }

    fun scan() {
        if (preview) {
            openDialog(DialogKind.Scan, "扫描二维码")
            return
        }
        addDevice()
        if (bridge == null) return
        scanner.launch(ScanOptions().setDesiredBarcodeFormats(ScanOptions.QR_CODE)
            .setPrompt("将电脑上的二维码放入框内").setBeepEnabled(false).setOrientationLocked(false))
    }

    val lifecycle = LocalLifecycleOwner.current.lifecycle
    DisposableEffect(bridge, dialog, lifecycle) {
        val observer = LifecycleEventObserver { owner, _ ->
            bridge?.setPairingOpen(dialog == DialogKind.Pair && owner.lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED))
        }
        if (bridge != null) lifecycle.addObserver(observer)
        onDispose {
            lifecycle.removeObserver(observer)
            bridge?.setPairingOpen(false)
        }
    }
    LaunchedEffect(state?.pairing, state?.issue) {
        if (state?.pairing == true) wasPairing = true
        else if (wasPairing) {
            wasPairing = false
            if (state?.issue == null && dialog == DialogKind.Pair) dialog = null
        }
    }
    LaunchedEffect(currentDevice, dialog) {
        if (!preview && bridge != null && currentDevice == null &&
            (dialog == DialogKind.Device || dialog == DialogKind.Unpair)) dialog = null
    }

    BackHandler(page != BridgePage.Home && dialog == null && detail == null && visiblePrompt == null && filePrompt == null && share == null) {
        page = BridgePage.Home
    }
    Box(
        Modifier.fillMaxSize().background(colors.canvas).windowInsetsPadding(WindowInsets.safeDrawing)
            .semantics { testTagsAsResourceId = true },
        contentAlignment = Alignment.TopCenter,
    ) {
        val overlay = dialog != null || detail != null || visiblePrompt != null || filePrompt != null || share != null
        Box(Modifier.widthIn(max = 700.dp).fillMaxSize().blur(if (overlay) 5.dp else 0.dp)) {
            val backdrop = if (Build.VERSION.SDK_INT >= 31) rememberGraphicsLayer() else null
            val capture = if (backdrop == null) Modifier else Modifier.drawWithContent {
                backdrop.record { this@drawWithContent.drawContent() }
                drawLayer(backdrop)
            }
            Column(Modifier.fillMaxSize().then(capture)) {
                val clear = if (page == BridgePage.Transfers && !preview && history.isNotEmpty()) {
                    { openDialog(DialogKind.ClearHistory, "清空传输记录？") }
                } else null
                TopBar(page, page == BridgePage.Devices || page == BridgePage.Home && devices.isNotEmpty(), ::addDevice, clear)
                AnimatedContent(
                    targetState = page,
                    transitionSpec = {
                        (fadeIn(tween(180)) + slideInVertically(tween(180)) { it / 45 })
                            .togetherWith(fadeOut(tween(150)))
                    },
                    modifier = Modifier.fillMaxSize(),
                    label = "page",
                ) { current ->
                    if (current == BridgePage.Transfers && !preview) {
                        TransferHistoryPage(activeFiles, pending, history, devices, bridge, fileActions, historyFilter,
                            selectFilter = { historyFilter = it }, view = { historyKey = it.key })
                    } else Column(
                        Modifier.fillMaxSize().verticalScroll(rememberScrollState())
                            .padding(start = 22.dp, end = 22.dp, top = 8.dp, bottom = 96.dp),
                        verticalArrangement = Arrangement.spacedBy(22.dp),
                    ) {
                        when (current) {
                            BridgePage.Home -> {
                                HomePage(
                                    devices, target, if (preview) transfer else null, preview, canSendText,
                                    onScan = ::scan,
                                    onNearby = ::addDevice,
                                    onReconnect = {
                                        if (preview) openDialog(DialogKind.Reconnect, "重新连接")
                                        else {
                                            bridge?.reconnect()
                                            Toast.makeText(context, "正在重新连接", Toast.LENGTH_SHORT).show()
                                        }
                                    },
                                    onTarget = { selected = it },
                                    onSend = { action ->
                                        when {
                                            preview -> openDialog(DialogKind.Send, action)
                                            target != null && action == "照片" -> fileActions.pickPhotos(target)
                                            target != null && action == "文件" -> {
                                                fileActions.clear()
                                                composeTarget = target
                                                openDialog(DialogKind.Send, "发送文件")
                                            }
                                            target != null && action == "文本" && canSendText -> {
                                                composeTarget = target
                                                openDialog(DialogKind.SendText, "发送文本")
                                            }
                                            else -> Unit
                                        }
                                    },
                                )
                                if (!preview) RecentTransferRows(activeFiles, pending, history, devices, bridge, fileActions) { historyKey = it.key }
                            }
                            BridgePage.Transfers -> TransfersPage(transfer)
                            BridgePage.Devices -> DevicesPage(devices) {
                                deviceId = it.id
                                openDialog(DialogKind.Device, it.name)
                            }
                            BridgePage.Settings -> {
                                if (backgroundOnline != null) BackgroundOnlineSettings(backgroundOnline)
                                SettingsPage(theme, setTheme, if (preview) scenario else null) { next ->
                                    scenario = next
                                    selected = next.devices().filter { it.online }.singleOrNull()?.name
                                    completed = null
                                    page = BridgePage.Home
                                }
                                if (!preview) ReceiveDirectorySettings(fileActions)
                            }
                        }
                    }
                }
            }
            NavigationBar(page, backdrop, Modifier.align(Alignment.BottomCenter)) { page = it }
        }
    }
    if (!preview) {
        when {
            visiblePrompt != null -> PairingConfirmation(visiblePrompt) { allow ->
                responded = visiblePrompt.requestId
                bridge?.respondToPairing(visiblePrompt.requestId, allow)
            }
            share != null -> ShareRecipientDialog(share, state?.devices.orEmpty(), bridge != null, connectionFailed,
                reconnect = { if (bridge == null) retryConnection() else bridge.reconnect() },
                send = { peer ->
                    val sent = share.send(bridge, peer) != null
                    if (sent) {
                        finishShare(share)
                        if (dialog == null && detail == null) {
                            historyFilter = HistoryFilter.Sent
                            page = BridgePage.Transfers
                        }
                    }
                    sent
                }, dismiss = { finishShare(share) },
            )
            filePrompt != null -> FileReceivePrompt(filePrompt, devices.firstOrNull { it.id == filePrompt.peer }?.name ?: "已配对设备",
                onDecision = { allow ->
                    dismissedReceives = dismissedReceives + filePrompt.id
                    bridge?.files?.approve(filePrompt.id, allow)
                }, onDismiss = { dismissedReceives = dismissedReceives + filePrompt.id },
            )
            detail != null -> {
                val peer = (detail as? HistoryEntry.Message)?.record?.peer
                TransferRecordDialog(detail, bridge, state?.devices?.any { it.id == peer && it.textReady } == true,
                    resent = { historyKey = null; historyFilter = HistoryFilter.Sent; page = BridgePage.Transfers },
                    dismiss = { historyKey = null })
            }
            dialog == DialogKind.ClearHistory && bridge != null -> ClearTransferHistory(bridge) { dialog = null }
            dialog == DialogKind.Send -> {
                val recipient = devices.firstOrNull { it.id == composeTarget }
                FileComposer(recipient?.name ?: "已配对设备", fileActions,
                    onSend = { composeTarget?.let(fileActions.send) }, onClose = { fileActions.clear(); dialog = null },
                )
            }
            dialog == DialogKind.SendText -> {
                val recipient = devices.firstOrNull { it.id == composeTarget }
                TextTransferComposer(recipient?.name ?: "已配对设备", send = { text ->
                    val queued = composeTarget?.let { bridge?.sendText(it, text) }
                    if (queued != null) { page = BridgePage.Transfers; historyFilter = HistoryFilter.Sent }
                    queued != null
                }, dismiss = { dialog = null })
            }
            dialog == DialogKind.Pair -> NearbyDevicesDialog(state, bridge != null, connectionFailed, scannerIssue,
                onScan = ::scan, onRetry = retryConnection,
                onSelect = { id -> scannerIssue = null; bridge?.pairNearby(id) },
                onDismiss = { bridge?.cancelPairing(); dialog = null },
            )
            dialog == DialogKind.Device && currentDevice != null && bridge != null -> DeviceSettingsDialog(
                currentDevice, bridge, state?.issue == "storage", verificationCodeAccess, openVerificationCodeAccess,
                onUnpair = { dialog = DialogKind.Unpair }, onDismiss = { dialog = null },
            )
            dialog == DialogKind.Unpair && currentDevice != null && bridge != null -> UnpairDialog(
                currentDevice, bridge,
                onSuccess = { dialog = null }, onDismiss = { dialog = DialogKind.Device },
            )
        }
    } else dialog?.let { kind ->
        val message = when (kind) {
            DialogKind.Pair -> "用手机扫描电脑上的配对二维码。"
            DialogKind.Scan -> "扫描电脑上的配对二维码。当前为界面演示。"
            DialogKind.Reconnect -> "设备仍处于离线状态。"
            DialogKind.Send -> "发送到 ${selected.orEmpty()}"
            DialogKind.Device -> if (devices.any { it.name == dialogTitle && it.online }) "在线 · 演示设备" else "离线 · 演示设备"
            DialogKind.Unpair, DialogKind.SendText, DialogKind.ClearHistory -> ""
        }
        AlertDialog(
            onDismissRequest = { dialog = null },
            shape = RoundedCornerShape(24.dp),
            containerColor = colors.rail,
            title = { Text(dialogTitle) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    if (kind == DialogKind.Scan) IconTile(Glyph.Scan)
                    Text(message)
                }
            },
            confirmButton = {
                when (kind) {
                    DialogKind.Pair -> TextButton(onClick = { openDialog(DialogKind.Scan, "扫描二维码") }) { Text("扫一扫") }
                    DialogKind.Send -> TextButton(onClick = {
                        completed = when (dialogTitle) {
                            "照片" -> "示例照片.jpg"
                            "文本" -> "示例文本"
                            else -> "示例文档.pdf"
                        }
                        completedTarget = selected.orEmpty()
                        dialog = null
                    }) { Text("演示发送") }
                    else -> TextButton(onClick = { dialog = null }) { Text("关闭") }
                }
            },
            dismissButton = if (kind == DialogKind.Pair || kind == DialogKind.Send) {
                { TextButton(onClick = { dialog = null }) { Text("关闭") } }
            } else null,
        )
    }
}

@Composable
private fun connectionSnapshot(bridge: LanBridge?): BridgeSnapshot? {
    val main = remember { Handler(Looper.getMainLooper()) }
    var snapshot by remember(bridge) { mutableStateOf(bridge?.snapshot) }
    DisposableEffect(bridge) {
        var attached = true
        val listener: () -> Unit = { main.post { if (attached) snapshot = bridge?.snapshot } }
        bridge?.addListener(listener)
        snapshot = bridge?.snapshot
        onDispose {
            attached = false
            bridge?.removeListener(listener)
        }
    }
    return snapshot
}

@Composable
private fun TopBar(page: BridgePage, canAdd: Boolean, onAdd: () -> Unit, clearHistory: (() -> Unit)?) {
    Row(
        Modifier.fillMaxWidth().heightIn(min = 72.dp).padding(start = 22.dp, end = 22.dp, top = 8.dp, bottom = 8.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        if (page == BridgePage.Home) IconTile(Glyph.Brand, strong = true)
        Text(
            if (page == BridgePage.Home) "LocalBridge" else page.label,
            Modifier.weight(1f).semantics { heading() },
            style = if (page == BridgePage.Home) MaterialTheme.typography.titleLarge else MaterialTheme.typography.headlineMedium,
        )
        if (canAdd) ActionButton("添加设备", Glyph.Add, onClick = onAdd)
        if (clearHistory != null) FileTextButton("清空记录", clearHistory, Modifier.testTag("history-clear"), primary = false)
    }
}

@Composable
private fun NavigationBar(page: BridgePage, backdrop: GraphicsLayer?, modifier: Modifier, select: (BridgePage) -> Unit) {
    val colors = LocalBridgeColors.current
    val shape = RoundedCornerShape(25.dp)
    Box(
        modifier.fillMaxWidth().padding(horizontal = 18.dp, vertical = 9.dp)
            .shadow(5.dp, shape).clip(shape).border(1.dp, colors.edge, shape),
    ) {
        if (backdrop != null) {
            // Sample the strip beneath the floating bar. Keep the icons and labels sharp.
            Box(Modifier.matchParentSize().background(colors.canvas).blur(14.dp).drawBehind {
                translate(-18.dp.toPx(), size.height + 9.dp.toPx() - backdrop.size.height) {
                    drawLayer(backdrop)
                }
            })
        }
        NavigationItems(page, select, if (backdrop == null) 0.96f else 0.78f)
    }
}

@Composable
private fun NavigationItems(page: BridgePage, select: (BridgePage) -> Unit, opacity: Float) {
    val colors = LocalBridgeColors.current
    val haptics = LocalHapticFeedback.current
    Row(
        Modifier.fillMaxWidth().background(colors.rail.copy(alpha = opacity)).selectableGroup().padding(5.dp),
        horizontalArrangement = Arrangement.spacedBy(4.dp),
    ) {
        BridgePage.entries.forEach { item ->
            val selected = page == item
            val chip = RoundedCornerShape(20.dp)
            val color = if (selected) colors.accentInk else colors.muted
            Column(
                Modifier.weight(1f).heightIn(min = 55.dp).testTag("nav-${item.name}").clip(chip)
                    .background(if (selected) colors.tint else androidx.compose.ui.graphics.Color.Transparent)
                    .selectable(selected, role = Role.Tab, onClick = {
                        if (!selected) haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                        select(item)
                    }).padding(vertical = 5.dp),
                verticalArrangement = Arrangement.spacedBy(3.dp, Alignment.CenterVertically),
                horizontalAlignment = Alignment.CenterHorizontally,
            ) {
                LineIcon(item.glyph, color)
                Text(item.label, color = color, style = MaterialTheme.typography.labelMedium, textAlign = TextAlign.Center)
            }
        }
    }
}
