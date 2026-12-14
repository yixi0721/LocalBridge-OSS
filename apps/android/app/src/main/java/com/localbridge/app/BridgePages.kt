package com.localbridge.app

import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp

@Composable
internal fun HomePage(
    devices: List<BridgeDevice>,
    selected: String?,
    transfer: BridgeTransfer?,
    preview: Boolean,
    textReady: Boolean,
    onScan: () -> Unit,
    onNearby: () -> Unit,
    onReconnect: () -> Unit,
    onTarget: (String) -> Unit,
    onSend: (String) -> Unit,
) {
    if (devices.isEmpty()) {
        PairingCard(onScan, if (preview) null else onNearby)
    } else {
        val allOffline = devices.none { it.online }
        Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
            Section(if (allOffline) "设备离线" else "发送到")
            Column(Modifier.selectableGroup(), verticalArrangement = Arrangement.spacedBy(7.dp)) {
                devices.forEachIndexed { index, device ->
                    DeviceCard(device, selected == device.id, target = true, id = index) { onTarget(device.id) }
                }
            }
            if (allOffline) ActionButton("重新连接", Glyph.Transfer, onClick = onReconnect)
        }
    }
    Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
        Section("快捷发送")
        val actions = listOf("照片" to Glyph.Photo, "文件" to Glyph.File, "文本" to Glyph.Text)
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            actions.forEach { (label, glyph) ->
                Shortcut(label, glyph, Modifier.weight(1f), enabled = selected != null && (preview || glyph != Glyph.Text || textReady)) { onSend(label) }
            }
        }
    }
    if (transfer != null) {
        Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
            Section(if (transfer.done) "最近传输" else "正在传输")
            TransferCard(transfer)
        }
    }
}

@Composable
@OptIn(ExperimentalLayoutApi::class)
private fun PairingCard(onScan: () -> Unit, onNearby: (() -> Unit)?) {
    val colors = LocalBridgeColors.current
    val shape = RoundedCornerShape(23.dp)
    Box(
        Modifier.fillMaxWidth().clip(shape)
            .background(Brush.linearGradient(listOf(colors.hero, colors.heroEnd)))
            .drawBehind {
                val center = Offset(size.width - 48.dp.toPx(), 48.dp.toPx())
                for (index in 0..3) {
                    drawCircle(
                        colors.accentInk.copy(alpha = 0.16f - 0.035f * index),
                        radius = (40 + index * 28).dp.toPx(), center = center,
                        style = Stroke(0.8.dp.toPx()),
                    )
                }
            }.border(1.dp, colors.edge, shape),
    ) {
        Box(
            Modifier.align(Alignment.TopEnd).padding(22.dp).size(52.dp)
                .background(colors.surface.copy(alpha = 0.76f), CircleShape),
            contentAlignment = Alignment.Center,
        ) {
            LineIcon(Glyph.Monitor, colors.accentInk, Modifier.size(28.dp))
        }
        Column(
            Modifier.padding(22.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp),
        ) {
            Text("连接电脑", Modifier.padding(end = 60.dp, top = 6.dp), style = MaterialTheme.typography.headlineMedium)
            Text("扫描电脑上的配对二维码", color = colors.muted, style = MaterialTheme.typography.bodyMedium)
            FlowRow(Modifier.padding(top = 12.dp), horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)) {
                ActionButton("扫一扫", Glyph.Scan, prominent = true, onClick = onScan)
                if (onNearby != null) ActionButton("附近设备", Glyph.Devices, onClick = onNearby)
            }
        }
    }
}

@Composable
private fun Shortcut(label: String, glyph: Glyph, modifier: Modifier, enabled: Boolean, onClick: () -> Unit) {
    val colors = LocalBridgeColors.current
    val shape = RoundedCornerShape(17.dp)
    val haptics = LocalHapticFeedback.current
    Column(
        modifier.heightIn(min = 93.dp).testTag("send-${glyph.name}").clip(shape).background(colors.surface)
            .border(1.dp, colors.edge, shape).clickable(enabled = enabled, role = Role.Button) {
                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                onClick()
            }.padding(horizontal = 5.dp, vertical = 9.dp),
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.spacedBy(6.dp, Alignment.CenterVertically),
    ) {
        if (enabled) {
            IconTile(glyph)
        } else {
            Box(Modifier.size(40.dp).background(colors.control, RoundedCornerShape(12.dp)), contentAlignment = Alignment.Center) {
                LineIcon(glyph, colors.muted)
            }
        }
        Text(label, color = if (enabled) colors.ink else colors.muted,
            textAlign = TextAlign.Center, style = MaterialTheme.typography.labelLarge)
    }
}

@Composable
internal fun TransfersPage(transfer: BridgeTransfer?) {
    if (transfer == null) {
        EmptyCard(Glyph.Transfer, "暂无传输记录")
    } else {
        Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
            Section(if (transfer.done) "传输记录" else "正在传输")
            TransferCard(transfer)
        }
    }
}

@Composable
internal fun DevicesPage(devices: List<BridgeDevice>, onDevice: (BridgeDevice) -> Unit) {
    if (devices.isEmpty()) {
        EmptyCard(Glyph.Devices, "暂无已配对设备")
    } else {
        Column(verticalArrangement = Arrangement.spacedBy(7.dp)) {
            devices.forEachIndexed { index, device ->
                DeviceCard(device, selected = false, target = false, id = index) { onDevice(device) }
            }
        }
    }
}

@Composable
private fun DeviceCard(device: BridgeDevice, selected: Boolean, target: Boolean, id: Int, onClick: () -> Unit) {
    val colors = LocalBridgeColors.current
    val shape = RoundedCornerShape(16.dp)
    val status by animateColorAsState(if (device.online) colors.online else colors.muted, tween(190), label = "device status")
    val action = if (target) {
        Modifier.selectable(selected, enabled = device.online, role = Role.RadioButton, onClick = onClick)
    } else {
        Modifier.clickable(role = Role.Button, onClick = onClick)
    }
    Row(
        Modifier.fillMaxWidth().testTag("device-$id").clip(shape)
            .background(if (selected) colors.tint else colors.surface)
            .border(1.dp, if (selected) colors.accentInk.copy(alpha = 0.35f) else colors.edge, shape)
            .then(action).padding(12.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(9.dp),
    ) {
        IconTile(Glyph.Monitor)
        Text(device.name, Modifier.weight(1f), style = MaterialTheme.typography.titleMedium)
        if (selected) LineIcon(Glyph.Check, colors.accentInk, Modifier.size(16.dp))
        Box(Modifier.size(6.dp).background(status, CircleShape))
        Text(if (device.online) "在线" else "离线", color = status, style = MaterialTheme.typography.labelMedium)
    }
}

@Composable
private fun TransferCard(transfer: BridgeTransfer) {
    val colors = LocalBridgeColors.current
    Card {
        Row(
            Modifier.fillMaxWidth().padding(13.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(10.dp),
        ) {
            IconTile(if (transfer.done) Glyph.Check else Glyph.File)
            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(3.dp)) {
                Text(transfer.name, style = MaterialTheme.typography.labelLarge)
                Text(transfer.detail, color = colors.muted, style = MaterialTheme.typography.labelMedium)
                if (!transfer.done) {
                    LinearProgressIndicator(
                        progress = { 0.64f }, modifier = Modifier.fillMaxWidth().padding(top = 4.dp)
                            .height(4.dp).clip(CircleShape),
                        color = Accent, trackColor = colors.control, gapSize = 0.dp, drawStopIndicator = {},
                    )
                }
            }
            Text(if (transfer.done) "已完成" else "64%", color = colors.accentInk, style = MaterialTheme.typography.labelLarge)
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun SettingsPage(
    theme: ThemeMode,
    setTheme: (ThemeMode) -> Unit,
    scenario: HomeScenario?,
    setScenario: (HomeScenario) -> Unit,
) {
    Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
        Section("外观")
        Card {
            FlowRow(
                Modifier.fillMaxWidth().selectableGroup().padding(12.dp),
                horizontalArrangement = Arrangement.spacedBy(6.dp),
                verticalArrangement = Arrangement.spacedBy(6.dp),
            ) {
                ThemeMode.entries.forEach {
                    Option(it.label, it == theme, "theme-${it.name}") { setTheme(it) }
                }
            }
        }
    }
    if (scenario != null) {
        Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
            Section("首页演示")
            Card {
                FlowRow(
                    Modifier.fillMaxWidth().selectableGroup().padding(12.dp),
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                    verticalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    HomeScenario.entries.forEach {
                        Option(it.label, it == scenario, "scenario-${it.name}") { setScenario(it) }
                    }
                }
            }
        }
    }
}
