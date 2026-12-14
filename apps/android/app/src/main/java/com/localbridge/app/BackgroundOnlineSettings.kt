package com.localbridge.app

import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp

internal enum class BackgroundOnlineIssue(val message: String, val action: String) {
    SystemLimit("系统已限制后台运行", "后台设置"),
    HonorLimit("在应用启动管理中允许后台活动", "后台设置"),
    NotificationsHidden("常驻通知已关闭", "通知设置"),
    ConnectionFailed("后台连接未启动", "重试"),
}

internal data class BackgroundOnlineSettingsUi(
    val enabled: Boolean,
    val issue: BackgroundOnlineIssue?,
    val onToggle: (Boolean) -> Unit,
    val onResolve: (BackgroundOnlineIssue) -> Unit,
)

@Composable
internal fun BackgroundOnlineSettings(setting: BackgroundOnlineSettingsUi) {
    Card {
        BridgeSwitchRow(
            title = stringResource(R.string.background_online), glyph = null, checked = setting.enabled,
            modifier = Modifier.testTag("background-online"), change = setting.onToggle,
        )
        setting.issue?.let { issue ->
            Column(Modifier.padding(start = 16.dp, end = 16.dp, bottom = 6.dp)) {
                Text(issue.message, color = LocalBridgeColors.current.muted, style = MaterialTheme.typography.bodyMedium)
                ConnectionAction(issue.action) { setting.onResolve(issue) }
            }
        }
    }
}
