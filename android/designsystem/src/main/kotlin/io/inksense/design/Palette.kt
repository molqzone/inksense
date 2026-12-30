package io.inksense.design

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

enum class Palette(val title: String, val base: Color, val well: Color, val panel: Color, val control: Color) {
    Obsidian("黑曜石", Color(0xFF0B0D11), Color(0xFF11151C), Color(0xFF151922), Color(0xFF1C212C)),
    Black("纯黑", Color.Black, Color(0xFF0A0A0D), Color(0xFF121215), Color(0xFF1A1A1E)),
    Paper("白纸", Color.White, Color(0xFFF3F5F8), Color.White, Color(0xFFECEFF4)),
}

@Composable
fun Studio(palette: Palette, contrast: Int, content: @Composable () -> Unit) {
    val paper = palette == Palette.Paper
    val base = if (paper) lightColorScheme() else darkColorScheme()
    val ink = if (paper) Color(0xFF0F172A) else Color(0xFFF2F4F8)
    val muted = if (paper) Color(0xFF475569) else Color(0xFF949BA6)
    val schemes = base.copy(
        primary = if (paper) Color(0xFF1E66D0) else Color(0xFF58A6FF),
        onPrimary = if (paper) Color.White else Color(0xFF0B0D11),
        primaryContainer = if (paper) Color(0xFFE6F0FD) else Color(0xFF1A2F4B),
        onSurface = ink,
        onBackground = ink,
        onSurfaceVariant = lerp(muted, ink, contrast * 0.35f),
        background = palette.base,
        surface = palette.panel,
        surfaceContainer = palette.well,
        surfaceVariant = palette.control,
        outlineVariant = ink.copy(alpha = 0.06f + contrast * 0.1f),
        secondary = if (paper) Color(0xFF1A8754) else Color(0xFF3FB950),
        error = if (paper) Color(0xFFD63E46) else Color(0xFFF85149),
    )
    MaterialTheme(colorScheme = schemes, content = content)
}

@Composable
fun Dot(color: Color) {
    Box(Modifier.size(6.dp).background(color, CircleShape))
}

@Composable
fun Section(label: String) {
    Text(
        label,
        Modifier.padding(top = 22.dp, bottom = 12.dp),
        fontSize = 14.sp,
        fontWeight = FontWeight.Medium,
        color = MaterialTheme.colorScheme.onSurfaceVariant,
    )
    HorizontalDivider(thickness = 0.5.dp)
}

@Composable
fun Setting(label: String, selected: Boolean, onChange: (Boolean) -> Unit) {
    Row(Modifier.fillMaxWidth().padding(vertical = 6.dp), verticalAlignment = Alignment.CenterVertically) {
        Text(label, Modifier.weight(1f), color = MaterialTheme.colorScheme.onBackground)
        Switch(checked = selected, onCheckedChange = onChange)
    }
}

@Composable
fun Metric(label: String, modifier: Modifier = Modifier) {
    Text(
        label,
        modifier,
        color = MaterialTheme.colorScheme.onSurfaceVariant,
        fontFamily = FontFamily.Monospace,
        fontSize = 12.sp,
        style = MaterialTheme.typography.labelMedium.copy(fontFeatureSettings = "tnum"),
    )
}
