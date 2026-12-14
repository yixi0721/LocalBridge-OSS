package com.localbridge.app

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.localbridge.app.connection.ConnectedDevice

@Composable
internal fun ShareRecipientDialog(share: SharedContent, devices: List<ConnectedDevice>, ready: Boolean, failed: Boolean,
    reconnect: () -> Unit, send: (String) -> Boolean, dismiss: () -> Unit) {
    val colors = LocalBridgeColors.current
    val targets = devices.filter(share::canSendTo)
    var sendFailed by remember(share) { mutableStateOf(false) }
    val status = when {
        share == SharedContent.Unsupported -> "无法读取分享内容"
        failed -> "连接不可用"
        !ready -> "正在启动连接…"
        targets.isEmpty() -> "暂无可用电脑"
        sendFailed -> "发送失败，请检查设备连接"
        else -> null
    }
    AlertDialog(
        onDismissRequest = dismiss,
        shape = RoundedCornerShape(24.dp), containerColor = colors.rail,
        title = { Text("发送到") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                when (share) {
                    is SharedContent.Files -> Text("${share.uris.size} 个文件", color = colors.muted)
                    is SharedContent.Text -> Text(share.value, color = colors.muted, maxLines = 3, overflow = TextOverflow.Ellipsis)
                    SharedContent.Unsupported -> Unit
                }
                if (status != null) Text(status, color = colors.muted)
                if (targets.isNotEmpty()) {
                    Column(Modifier.heightIn(max = 228.dp).verticalScroll(rememberScrollState())) {
                        targets.forEach { target ->
                            Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(12.dp))
                                .clickable(role = Role.Button) { sendFailed = !send(target.id) }
                                .padding(horizontal = 4.dp, vertical = 8.dp),
                                horizontalArrangement = Arrangement.spacedBy(10.dp), verticalAlignment = Alignment.CenterVertically) {
                                IconTile(Glyph.Monitor)
                                Text(target.name, style = MaterialTheme.typography.titleMedium, maxLines = 1,
                                    overflow = TextOverflow.Ellipsis)
                            }
                        }
                    }
                }
            }
        },
        confirmButton = {
            if (share != SharedContent.Unsupported && (failed || ready && targets.isEmpty())) {
                TextButton(onClick = reconnect) { Text("重新连接") }
            }
        },
        dismissButton = { TextButton(onClick = dismiss) { Text("取消") } },
    )
}
