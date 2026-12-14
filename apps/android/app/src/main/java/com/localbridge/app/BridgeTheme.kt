package com.localbridge.app

import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.LocalContentColor
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.sp

internal enum class ThemeMode(val label: String) {
    System("跟随系统"), Light("浅色"), Dark("深色")
}

internal data class BridgeColors(
    val canvas: Color,
    val rail: Color,
    val surface: Color,
    val ink: Color,
    val muted: Color,
    val edge: Color,
    val control: Color,
    val tint: Color,
    val accentInk: Color,
    val hero: Color,
    val heroEnd: Color,
    val online: Color,
)

private val light = BridgeColors(
    Color(0xFFF5F5F7), Color(0xFFF8FAFF), Color.White, Color(0xFF17181D),
    Color(0xFF5D626D), Color(0xFFDFE3EA), Color(0xFFEEF1F6), Color(0xFFE7F2FF),
    Color(0xFF005EC4), Color(0xFFF8FBFF), Color(0xFFD8E9FF), Color(0xFF187849),
)
private val dark = BridgeColors(
    Color(0xFF1C1C1E), Color(0xFF22242A), Color(0xFF262629), Color(0xFFF2F3F6),
    Color(0xFFABB0BC), Color(0xFF3C3D45), Color(0xFF32343C), Color(0xFF263952),
    Color(0xFF92C5FF), Color(0xFF232A35), Color(0xFF213852), Color(0xFF6CDB9C),
)
internal val Accent = Color(0xFF007AFF)
internal val ActionBlue = Color(0xFF0065D7)
internal val LocalBridgeColors = staticCompositionLocalOf { light }

private val bridgeTypography = Typography(
    headlineMedium = TextStyle(fontSize = 28.sp, lineHeight = 36.sp, fontWeight = FontWeight.SemiBold),
    titleLarge = TextStyle(fontSize = 23.sp, lineHeight = 30.sp, fontWeight = FontWeight.SemiBold),
    titleMedium = TextStyle(fontSize = 17.sp, lineHeight = 24.sp, fontWeight = FontWeight.SemiBold),
    bodyLarge = TextStyle(fontSize = 16.sp, lineHeight = 23.sp),
    bodyMedium = TextStyle(fontSize = 14.sp, lineHeight = 21.sp),
    labelLarge = TextStyle(fontSize = 14.sp, lineHeight = 20.sp, fontWeight = FontWeight.SemiBold),
    labelMedium = TextStyle(fontSize = 12.sp, lineHeight = 17.sp, fontWeight = FontWeight.Medium),
)

@Composable
internal fun BridgeTheme(mode: ThemeMode, content: @Composable (isDark: Boolean) -> Unit) {
    val isDark = mode == ThemeMode.Dark || mode == ThemeMode.System && isSystemInDarkTheme()
    val target = if (isDark) dark else light
    val colors = BridgeColors(
        smooth(target.canvas), smooth(target.rail), smooth(target.surface), smooth(target.ink),
        smooth(target.muted), smooth(target.edge), smooth(target.control), smooth(target.tint),
        smooth(target.accentInk), smooth(target.hero), smooth(target.heroEnd), smooth(target.online),
    )
    val base = if (isDark) darkColorScheme() else lightColorScheme()
    val scheme = base.copy(
        primary = ActionBlue, onPrimary = Color.White, primaryContainer = colors.tint,
        onPrimaryContainer = colors.accentInk, background = colors.canvas, onBackground = colors.ink,
        surface = colors.surface, onSurface = colors.ink, onSurfaceVariant = colors.muted,
        outline = colors.edge, outlineVariant = colors.edge,
    )
    CompositionLocalProvider(LocalBridgeColors provides colors, LocalContentColor provides colors.ink) {
        MaterialTheme(colorScheme = scheme, typography = bridgeTypography) { content(isDark) }
    }
}

@Composable
private fun smooth(color: Color): Color {
    val value by animateColorAsState(color, tween(210), label = "surface color")
    return value
}
