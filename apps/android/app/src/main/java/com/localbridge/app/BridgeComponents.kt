package com.localbridge.app

import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.scale
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.scale
import androidx.compose.ui.graphics.vector.PathParser
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp

internal enum class Glyph(val path: String) {
    Brand("M3,15 C6,15 6,8 9,8 M9,15 C12,15 12,8 15,8 M15,15 C18,15 18,8 21,8"),
    Home("M3,11 L12,4 21,11 M5.5,10 V20 H10 V15 H14 V20 H18.5 V10"),
    Transfer("M4,8 H20 M16,4 L20,8 16,12 M20,16 H4 M8,12 L4,16 8,20"),
    Devices("M3,5 H17 V16 H3 Z M7,20 H13 M10,16 V20 M20,9 H22 V20 H18 V18"),
    Settings("M4,6 H20 M4,12 H20 M4,18 H20 M8,3 V9 M16,9 V15 M10,15 V21"),
    Add("M12,4 V20 M4,12 H20"),
    File("M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19 M9,13 H16 M9,17 H16"),
    Folder("M3,6 H10 L12,8 H21 V20 H3 Z"),
    Text("M4,5 H20 V16 H10 L5,20 V16 H4 Z M8,9 H16 M8,12 H13"),
    Arrow("M9,6 L15,12 9,18"),
    Photo("M4,4 H20 V20 H4 Z M4,16 L9,11 13,15 16,12 20,16 M15,8 H16"),
    Check("M5,12 L10,17 19,7"),
    Monitor("M3,4 H21 V16 H3 Z M7,20 H17 M12,16 V20"),
    Scan("M4,9 V4 H9 M15,4 H20 V9 M20,15 V20 H15 M9,20 H4 V15 M7,12 H17"),
    Close("M6,6 L18,18 M6,18 L18,6"),
    Send("M3,10 L21,3 14,21 11,13 Z M11,13 L21,3"),
    Paste("M9,5 H5 V21 H19 V5 H15 M9,3 H15 V7 H9 Z M9,12 H15 M9,16 H13"),
    Copy("M9,9 H20 V21 H9 Z M15,6 V3 H4 V15 H6"),
    Open("M13,4 H20 V11 M20,4 L10,14 M18,14 V20 H4 V6 H10"),
    Delete("M4,6 H20 M9,6 V3 H15 V6 M6,6 L7,21 H17 L18,6 M10,10 V17 M14,10 V17"),
    Receive("M12,3 V15 M7,10 L12,15 17,10 M4,15 V20 H20 V15"),
    Code("M12,3 L20,6 V11 Q20,17 12,21 Q4,17 4,11 V6 Z M9,12 L11,14 15,10"),
    Link("M10,14 L14,10 M8,11 L6,13 A4,4 0 0 0 12,19 L15,16 M16,13 L18,11 A4,4 0 0 0 12,5 L9,8"),
}

@Composable
internal fun LineIcon(glyph: Glyph, tint: Color, modifier: Modifier = Modifier.size(22.dp)) {
    val path = remember(glyph) { PathParser().parsePathString(glyph.path).toPath() }
    Canvas(modifier) {
        scale(size.width / 24f, size.height / 24f, pivot = androidx.compose.ui.geometry.Offset.Zero) {
            drawPath(path, tint, style = Stroke(1.65f, cap = StrokeCap.Round, join = StrokeJoin.Round))
        }
    }
}

@Composable
internal fun IconTile(glyph: Glyph, modifier: Modifier = Modifier, strong: Boolean = false) {
    val colors = LocalBridgeColors.current
    Box(
        modifier.size(40.dp).background(if (strong) Accent else colors.tint, RoundedCornerShape(12.dp)),
        contentAlignment = Alignment.Center,
    ) {
        LineIcon(glyph, if (strong) Color.White else colors.accentInk)
    }
}

@Composable
internal fun Section(title: String) {
    Text(title, Modifier.semantics { heading() }, style = MaterialTheme.typography.titleMedium)
}

@Composable
internal fun Card(
    modifier: Modifier = Modifier,
    content: @Composable ColumnScope.() -> Unit,
) {
    val colors = LocalBridgeColors.current
    val shape = RoundedCornerShape(20.dp)
    Column(
        modifier.fillMaxWidth().clip(shape).background(colors.surface).border(1.dp, colors.edge, shape),
        content = content,
    )
}

@Composable
internal fun BridgeSwitchRow(
    title: String,
    glyph: Glyph?,
    checked: Boolean,
    modifier: Modifier = Modifier,
    change: (Boolean) -> Unit,
) {
    val colors = LocalBridgeColors.current
    Row(modifier.fillMaxWidth().heightIn(min = 58.dp).toggleable(checked, role = Role.Switch, onValueChange = change)
        .padding(horizontal = 16.dp, vertical = 8.dp),
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
        if (glyph != null) LineIcon(glyph, colors.accentInk)
        Text(title, Modifier.weight(1f), style = MaterialTheme.typography.bodyLarge)
        Switch(checked, onCheckedChange = null, colors = SwitchDefaults.colors(
            uncheckedThumbColor = colors.muted, uncheckedTrackColor = colors.control, uncheckedBorderColor = colors.edge,
        ))
    }
}

@Composable
internal fun EmptyCard(glyph: Glyph, label: String) {
    Card {
        Column(
            Modifier.fillMaxWidth().padding(28.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            IconTile(glyph)
            Text(
                label, color = LocalBridgeColors.current.muted, textAlign = TextAlign.Center,
                style = MaterialTheme.typography.bodyMedium,
            )
        }
    }
}

@Composable
internal fun ActionButton(
    label: String,
    glyph: Glyph? = null,
    prominent: Boolean = false,
    onClick: () -> Unit,
) {
    val colors = LocalBridgeColors.current
    val source = remember { MutableInteractionSource() }
    val pressed by source.collectIsPressedAsState()
    val scale by animateFloatAsState(if (pressed) 0.97f else 1f, tween(150), label = "button press")
    val haptics = LocalHapticFeedback.current
    Button(
        onClick = {
            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
            onClick()
        },
        modifier = Modifier.heightIn(min = 48.dp).scale(scale),
        interactionSource = source,
        colors = ButtonDefaults.buttonColors(
            containerColor = if (prominent) ActionBlue else colors.control,
            contentColor = if (prominent) Color.White else colors.ink,
        ),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(7.dp)) {
            if (glyph != null) LineIcon(glyph, if (prominent) Color.White else colors.ink, Modifier.size(17.dp))
            Text(label, style = MaterialTheme.typography.labelLarge)
        }
    }
}

@Composable
internal fun Option(label: String, selected: Boolean, id: String, onClick: () -> Unit) {
    val colors = LocalBridgeColors.current
    val haptics = LocalHapticFeedback.current
    Row(
        Modifier.testTag(id).heightIn(min = 48.dp).clip(CircleShape)
            .background(if (selected) colors.tint else colors.control)
            .selectable(selected, role = Role.RadioButton, onClick = {
                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                onClick()
            }).padding(horizontal = 14.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(5.dp),
    ) {
        if (selected) LineIcon(Glyph.Check, colors.accentInk, Modifier.size(15.dp))
        Text(label, color = if (selected) colors.accentInk else colors.ink, style = MaterialTheme.typography.labelLarge)
    }
}
