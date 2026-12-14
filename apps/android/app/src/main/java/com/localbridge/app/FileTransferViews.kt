package com.localbridge.app

import android.os.Handler
import android.os.Looper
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
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.localbridge.app.connection.FileTransferView
import com.localbridge.app.connection.FileTransferRecord
import com.localbridge.app.connection.FileTransfers
import com.localbridge.app.connection.TransferPhase
import java.util.Locale
import kotlin.math.ceil

internal data class FileTransferState(val snapshot: List<FileTransferView>, val history: List<FileTransferRecord>)

@Composable
internal fun fileTransferSnapshot(files: FileTransfers?): FileTransferState {
    val main = remember { Handler(Looper.getMainLooper()) }
    fun load() = FileTransferState(files?.snapshot.orEmpty(), files?.history.orEmpty())
    var snapshot by remember(files) { mutableStateOf(load()) }
    DisposableEffect(files) {
        var attached = true
        val listener: () -> Unit = { main.post { if (attached) snapshot = load() } }
        files?.addListener(listener)
        snapshot = load()
        onDispose {
            attached = false
            files?.removeListener(listener)
        }
    }
    return snapshot
}

@Composable
internal fun FileComposer(device: String, files: FileTransferActions, onSend: () -> Unit, onClose: () -> Unit) {
    val colors = LocalBridgeColors.current
    val selections = listOfNotNull(
        "${files.fileCount} 个文件".takeIf { files.fileCount > 0 },
        "${files.folderCount} 个文件夹".takeIf { files.folderCount > 0 },
    )
    BridgeSheet("发送文件", Glyph.File, onClose, subtitle = "发送到 $device",
        footer = {
            SheetAction("发送", Glyph.Send, Modifier.fillMaxWidth().testTag("file-send"),
                enabled = selections.isNotEmpty(), onClick = onSend)
        },
    ) {
        Card {
            FileSource("选择文件", Glyph.File, files.pickDocuments)
            HorizontalDivider(Modifier.padding(start = 50.dp), color = colors.edge)
            FileSource("选择文件夹", Glyph.Folder, files.pickFolder)
            HorizontalDivider(Modifier.padding(start = 50.dp), color = colors.edge)
            FileSource("粘贴", Glyph.Paste, files.paste)
        }
        if (selections.isNotEmpty()) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                LineIcon(Glyph.Check, colors.online, Modifier.size(18.dp))
                Text(selections.joinToString("  ·  "), color = colors.ink, style = MaterialTheme.typography.bodyMedium)
            }
        }
    }
}

@Composable
private fun FileSource(label: String, glyph: Glyph, select: () -> Unit) {
    val colors = LocalBridgeColors.current
    val haptics = LocalHapticFeedback.current
    Row(Modifier.fillMaxWidth().heightIn(min = 58.dp).clickable(role = Role.Button) {
        haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
        select()
    }.padding(horizontal = 16.dp, vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
        LineIcon(glyph, colors.accentInk)
        Text(label, Modifier.weight(1f), style = MaterialTheme.typography.bodyLarge)
        LineIcon(Glyph.Arrow, colors.muted, Modifier.size(16.dp))
    }
}

@Composable
internal fun FileReceivePrompt(item: FileTransferView, device: String, onDecision: (Boolean) -> Unit, onDismiss: () -> Unit) {
    val colors = LocalBridgeColors.current
    AlertDialog(
        onDismissRequest = onDismiss,
        shape = RoundedCornerShape(24.dp),
        containerColor = colors.rail,
        title = { Text("接收文件", color = colors.ink) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text(itemTitle(item), color = colors.ink, style = MaterialTheme.typography.titleMedium, maxLines = 2, overflow = TextOverflow.Ellipsis)
                Text("来自 $device  ·  ${byteLabel(item.total.toDouble())}", color = colors.muted, style = MaterialTheme.typography.bodyMedium)
            }
        },
        confirmButton = { FileTextButton("接收", { onDecision(true) }, Modifier.testTag("file-accept")) },
        dismissButton = { FileTextButton("拒绝", { onDecision(false) }, primary = false) },
    )
}

@Composable
internal fun ReceiveDirectorySettings(files: FileTransferActions) {
    Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
        Section("接收目录")
        Card {
            ReceiveDirectoryRow("照片目录", files.photoDirectory) { files.changeDirectory(true) }
            HorizontalDivider(Modifier.padding(horizontal = 14.dp), color = LocalBridgeColors.current.edge)
            ReceiveDirectoryRow("文件目录", files.fileDirectory) { files.changeDirectory(false) }
        }
    }
}

@Composable
private fun ReceiveDirectoryRow(label: String, value: String, onChange: () -> Unit) {
    val colors = LocalBridgeColors.current
    Row(Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 8.dp), verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Text(label, style = MaterialTheme.typography.labelLarge, color = colors.ink)
            Text(value, color = colors.muted, style = MaterialTheme.typography.labelMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
        FileTextButton("更改", onChange)
    }
}

@Composable
@OptIn(ExperimentalLayoutApi::class)
internal fun FileTransferRow(item: FileTransferView, device: String, engine: FileTransfers?, actions: FileTransferActions) {
    val colors = LocalBridgeColors.current
    val progress = if (item.total > 0) (item.bytes.toDouble() / item.total).coerceIn(0.0, 1.0) else 0.0
    Card(Modifier.testTag("file-batch-${item.id}")) {
        Column(Modifier.padding(13.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(9.dp)) {
                IconTile(if (item.phase == TransferPhase.Completed) Glyph.Check else Glyph.File)
                Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                    Text(itemTitle(item), color = colors.ink, style = MaterialTheme.typography.labelLarge, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    val direction = if (item.incoming) "来自 $device" else "发送到 $device"
                    Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                        Text(direction, Modifier.weight(1f, fill = false), color = colors.muted,
                            style = MaterialTheme.typography.labelMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        if (item.items > 0) Text("· ${byteLabel(item.total.toDouble())}", color = colors.muted,
                            style = MaterialTheme.typography.labelMedium, maxLines = 1)
                    }
                }
                Text(phaseLabel(item.phase, progress), color = if (item.phase == TransferPhase.Failed) MaterialTheme.colorScheme.error else colors.accentInk,
                    style = MaterialTheme.typography.labelMedium)
            }
            if (item.phase == TransferPhase.Transferring || item.phase == TransferPhase.Paused) {
                LinearProgressIndicator(progress = { progress.toFloat() }, modifier = Modifier.fillMaxWidth().testTag("file-progress"), color = Accent, trackColor = colors.control)
                if (item.bytesPerSecond > 0) Text(rateLabel(item), color = colors.muted, style = MaterialTheme.typography.labelMedium)
            }
            if (!isFinished(item.phase) && (item.phase != TransferPhase.Saving || !item.incoming)) {
                FlowRow(Modifier.align(Alignment.End), horizontalArrangement = Arrangement.spacedBy(5.dp)) {
                    when (item.phase) {
                        TransferPhase.AwaitingApproval -> {
                            FileTextButton("拒绝", { engine?.approve(item.id, false) }, primary = false)
                            FileTextButton("接收", { engine?.approve(item.id, true) })
                        }
                        TransferPhase.Transferring -> FileTextButton("暂停", { engine?.pause(item.id) })
                        TransferPhase.Paused -> FileTextButton("继续", { engine?.resume(item.id) })
                        TransferPhase.DirectoryUnavailable -> {
                            FileTextButton("重试", { actions.retry(item.id) })
                            FileTextButton("选择临时目录", { actions.temporaryDirectory(item.id) })
                        }
                        else -> Unit
                    }
                    if (item.phase != TransferPhase.AwaitingApproval) FileTextButton("取消", { engine?.cancel(item.id) }, primary = false)
                }
            }
        }
    }
}

@Composable
internal fun FileTextButton(label: String, onClick: () -> Unit, modifier: Modifier = Modifier, enabled: Boolean = true, primary: Boolean = true) {
    val colors = LocalBridgeColors.current
    TextButton(onClick = onClick, modifier = modifier, enabled = enabled, colors = ButtonDefaults.textButtonColors(
        contentColor = if (primary) colors.accentInk else colors.muted,
        disabledContentColor = colors.muted,
    )) { Text(label) }
}

internal fun isFinished(phase: TransferPhase) = when (phase) {
    TransferPhase.Completed, TransferPhase.Rejected, TransferPhase.Canceled, TransferPhase.Failed -> true
    else -> false
}

private fun itemTitle(item: FileTransferView) = if (item.items > 1) "${item.name} 等 ${item.items} 项" else item.name.ifEmpty { "文件" }

internal fun phaseLabel(phase: TransferPhase, progress: Double) = when (phase) {
    TransferPhase.Preparing -> "准备中"
    TransferPhase.Queued -> "排队中"
    TransferPhase.Reconnecting -> "等待重连"
    TransferPhase.AwaitingApproval -> "待接收"
    TransferPhase.WaitingForReceiver -> "等待对方接收"
    TransferPhase.Transferring -> "${(progress * 100).toInt()}%"
    TransferPhase.Paused, TransferPhase.RemotePaused -> "已暂停"
    TransferPhase.DirectoryUnavailable -> "接收目录不可用"
    TransferPhase.RemoteDirectoryUnavailable -> "对方目录不可用"
    TransferPhase.Saving -> "正在保存"
    TransferPhase.Completed -> "已完成"
    TransferPhase.Rejected -> "已拒绝"
    TransferPhase.Canceled -> "已取消"
    TransferPhase.Failed -> "传输失败"
}

internal fun byteLabel(bytes: Double): String {
    val units = listOf("B", "KB", "MB", "GB", "TB", "PB")
    var number = bytes
    var unit = 0
    while (number >= 1024 && unit < units.lastIndex) {
        number /= 1024
        unit++
    }
    return "${decimalLabel(number)} ${units[unit]}"
}

private fun rateLabel(item: FileTransferView): String {
    val seconds = ceil((item.total - item.bytes) / item.bytesPerSecond).coerceAtLeast(1.0)
    val remaining = when {
        seconds < 60 -> "${seconds.toInt()} 秒"
        seconds < 3600 -> "${ceil(seconds / 60).toInt()} 分钟"
        else -> "${decimalLabel(seconds / 3600)} 小时"
    }
    return "${byteLabel(item.bytesPerSecond)}/s  ·  约 $remaining"
}

private fun decimalLabel(value: Double) = String.format(Locale.ROOT, "%.1f", value).removeSuffix(".0")
