package com.localbridge.app

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.navigationBars
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBars
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.SheetValue
import androidx.compose.material3.Text
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.ExperimentalComposeUiApi
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.platform.LocalWindowInfo
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.testTagsAsResourceId
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.DialogWindowProvider
import androidx.core.view.WindowCompat
import kotlinx.coroutines.flow.first

@Composable
internal fun compactSheet() = LocalConfiguration.current.screenHeightDp < 680

@OptIn(ExperimentalMaterial3Api::class, ExperimentalComposeUiApi::class)
@Composable
internal fun BridgeSheet(
    title: String,
    glyph: Glyph,
    dismiss: () -> Unit,
    subtitle: String? = null,
    dismissEnabled: Boolean = true,
    initialFocus: FocusRequester? = null,
    footer: (@Composable () -> Unit)? = null,
    content: @Composable () -> Unit,
) {
    val colors = LocalBridgeColors.current
    val compact = compactSheet()
    val gap = if (compact) 10.dp else 16.dp
    val handlePadding = if (compact) 6.dp else 10.dp
    val systemBars = with(LocalDensity.current) {
        (WindowInsets.statusBars.getTop(this) + WindowInsets.navigationBars.getBottom(this)).toDp()
    }
    // Limit only the scroll area and footer. The sheet needs the full window to anchor to the bottom or IME.
    val contentHeight = (LocalConfiguration.current.screenHeightDp.dp - systemBars - handlePadding * 2 - 4.dp)
        .coerceAtLeast(0.dp)
    val mayDismiss = rememberUpdatedState(dismissEnabled)
    val state = rememberModalBottomSheetState(skipPartiallyExpanded = true,
        confirmValueChange = { it != SheetValue.Hidden || mayDismiss.value })
    ModalBottomSheet(
        onDismissRequest = { if (dismissEnabled) dismiss() },
        sheetState = state,
        shape = RoundedCornerShape(topStart = 30.dp, topEnd = 30.dp),
        containerColor = colors.rail,
        contentColor = colors.ink,
        scrimColor = Color.Black.copy(alpha = .24f),
        dragHandle = {
            Box(Modifier.padding(vertical = handlePadding).size(36.dp, 4.dp)
                .background(colors.muted.copy(alpha = .32f), CircleShape))
        },
    ) {
        // Material's sheet has its own window, which may inherit a different system theme.
        val sheetWindow = (LocalView.current.parent as? DialogWindowProvider)?.window
        if (sheetWindow != null) {
            val light = colors.rail.luminance() > .5f
            SideEffect {
                WindowCompat.getInsetsController(sheetWindow, sheetWindow.decorView).apply {
                    isAppearanceLightStatusBars = light
                    isAppearanceLightNavigationBars = light
                }
            }
        }
        // Wait for this window, once. A recomposition must not reopen a dismissed keyboard.
        if (initialFocus != null) {
            val window = LocalWindowInfo.current
            val keyboard = LocalSoftwareKeyboardController.current
            LaunchedEffect(initialFocus) {
                snapshotFlow { window.isWindowFocused && state.isVisible }.first { it }
                initialFocus.requestFocus()
                keyboard?.show()
            }
        }
        Column(Modifier.fillMaxWidth().heightIn(max = contentHeight).semantics { testTagsAsResourceId = true }
            .padding(start = 20.dp, end = 20.dp, bottom = gap)) {
            Column(Modifier.weight(1f, fill = false).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(gap)) {
                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    IconTile(glyph)
                    Column(Modifier.weight(1f).padding(start = 12.dp, end = 4.dp)) {
                        Text(title, Modifier.semantics { heading() }, maxLines = 1, overflow = TextOverflow.MiddleEllipsis,
                            style = if (compact) MaterialTheme.typography.titleMedium else MaterialTheme.typography.titleLarge)
                        if (subtitle != null) Text(subtitle, color = colors.muted, style = MaterialTheme.typography.bodyMedium)
                    }
                    IconButton(onClick = dismiss, enabled = dismissEnabled,
                        modifier = Modifier.testTag("sheet-close").semantics { contentDescription = "关闭" }) {
                        Box(Modifier.size(32.dp).background(colors.control, CircleShape), contentAlignment = Alignment.Center) {
                            LineIcon(Glyph.Close, colors.muted, Modifier.size(18.dp))
                        }
                    }
                }
                content()
            }
            if (footer != null) Box(Modifier.fillMaxWidth().padding(top = gap)) { footer() }
        }
    }
}

@Composable
internal fun sheetFieldColors() = with(LocalBridgeColors.current) {
    OutlinedTextFieldDefaults.colors(
        focusedContainerColor = surface, unfocusedContainerColor = surface, errorContainerColor = surface,
        focusedBorderColor = accentInk, unfocusedBorderColor = edge, cursorColor = accentInk,
        focusedLabelColor = accentInk, unfocusedLabelColor = muted,
    )
}

internal enum class SheetActionStyle { Primary, Secondary, Plain, Destructive }

@Composable
internal fun SheetAction(
    label: String,
    glyph: Glyph?,
    modifier: Modifier = Modifier,
    style: SheetActionStyle = SheetActionStyle.Primary,
    enabled: Boolean = true,
    onClick: () -> Unit,
) {
    val colors = LocalBridgeColors.current
    val haptics = LocalHapticFeedback.current
    val background = when (style) {
        SheetActionStyle.Primary -> ActionBlue
        SheetActionStyle.Secondary -> colors.tint
        else -> Color.Transparent
    }
    val foreground = when (style) {
        SheetActionStyle.Primary -> Color.White
        SheetActionStyle.Destructive -> MaterialTheme.colorScheme.error
        else -> colors.accentInk
    }
    Button(
        onClick = { haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove); onClick() },
        modifier = modifier.heightIn(min = 50.dp),
        enabled = enabled,
        contentPadding = PaddingValues(horizontal = 12.dp, vertical = 10.dp),
        colors = ButtonDefaults.buttonColors(containerColor = background, contentColor = foreground,
            disabledContainerColor = colors.control, disabledContentColor = colors.muted),
    ) {
        if (glyph != null) LineIcon(glyph, if (enabled) foreground else colors.muted,
            Modifier.padding(end = 7.dp).size(19.dp))
        Text(label, style = MaterialTheme.typography.titleMedium, textAlign = TextAlign.Center)
    }
}

@Composable
internal fun SheetActionPair(first: @Composable (Modifier) -> Unit, second: @Composable (Modifier) -> Unit) {
    BoxWithConstraints(Modifier.fillMaxWidth()) {
        if (maxWidth < (288 * LocalDensity.current.fontScale).dp) {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                first(Modifier.fillMaxWidth())
                second(Modifier.fillMaxWidth())
            }
        } else {
            Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                first(Modifier.weight(1f))
                second(Modifier.weight(1f))
            }
        }
    }
}
