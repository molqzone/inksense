package io.inksense.app

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.RectangleShape
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.inksense.design.Dot
import io.inksense.design.Metric
import io.inksense.design.Palette
import io.inksense.design.Section
import io.inksense.design.Setting

@Composable
fun Lobby(
    hosts: List<Host>,
    settings: Options,
    update: (Options) -> Unit,
    busy: Host?,
    issue: String?,
    pairing: Host?,
    connect: (Host) -> Unit,
    pair: (String?) -> Unit,
) {
    val colors = MaterialTheme.colorScheme
    var preferences by remember { mutableStateOf(false) }
    Column(
        Modifier.fillMaxSize().background(colors.background).safeDrawingPadding()
            .verticalScroll(rememberScrollState()).padding(horizontal = 42.dp, vertical = 24.dp),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Canvas(Modifier.size(30.dp)) {
                drawLine(colors.primary, Offset(size.width * .62f, 0f), Offset(0f, size.height), size.width * .18f)
                drawLine(
                    colors.primary,
                    Offset(size.width, size.height * .22f),
                    Offset(size.width * .52f, size.height),
                    size.width * .18f,
                )
            }
            Text(
                "InkSense",
                Modifier.padding(horizontal = 16.dp).weight(1f),
                fontSize = 23.sp,
                color = colors.onBackground,
                fontWeight = FontWeight.SemiBold,
            )
            TextButton(onClick = { preferences = !preferences }) {
                Text(if (preferences) "返回连接" else "偏好设置")
            }
        }
        if (preferences) {
            Section("外观")
            Choices(Palette.entries.map { it.title }, settings.palette.ordinal) {
                update(settings.copy(palette = Palette.entries[it]))
            }
            Section("对比度")
            Choices(listOf("标准", "中等", "高"), settings.contrast) { update(settings.copy(contrast = it)) }
            Setting("减弱动态效果", settings.reduceMotion) { update(settings.copy(reduceMotion = it)) }
            Section("画布")
            Setting("本地笔尖光标", settings.cursor) { update(settings.copy(cursor = it)) }
            Setting("淡色预测笔迹", settings.predict) { update(settings.copy(predict = it)) }
            Setting("快捷条靠右", settings.right) { update(settings.copy(right = it)) }
        } else {
            Text(
                "连接电脑",
                Modifier.padding(top = 34.dp, bottom = 12.dp),
                fontSize = 32.sp,
                color = colors.onBackground,
                fontWeight = FontWeight.SemiBold,
            )
            Text(
                "在 Windows 上打开 InkSense，选择同一局域网内的电脑或使用 USB 连接。",
                lineHeight = 24.sp,
                color = colors.onSurfaceVariant,
            )
            if (issue != null) Text(issue, Modifier.padding(top = 12.dp), color = colors.error)
            Section("有线连接")
            DeviceRow(Host.USB, "用数据线连接电脑，并允许 USB 调试", busy, connect)
            Setting("插线后自动连接", settings.autoUsb) { update(settings.copy(autoUsb = it)) }
            Section("局域网")
            if (hosts.isEmpty()) {
                Text("正在查找附近的电脑…", Modifier.padding(vertical = 18.dp), color = colors.onSurfaceVariant)
            }
            for (host in hosts) {
                val suffix = if (host.address == settings.last) "  ·  上次连接" else ""
                DeviceRow(host, host.address + suffix, busy, connect)
            }
        }
    }
    if (pairing != null) PairDialog(pairing, issue, pair)
}

@Composable
private fun Choices(labels: List<String>, selected: Int, select: (Int) -> Unit) {
    val colors = MaterialTheme.colorScheme
    Row(Modifier.fillMaxWidth().padding(vertical = 12.dp).background(colors.surfaceContainer)) {
        labels.forEachIndexed { index, label ->
            val chosen = index == selected
            Box(
                Modifier.weight(1f).background(if (chosen) colors.primaryContainer else colors.surfaceContainer)
                    .clickable { select(index) }.padding(14.dp),
                contentAlignment = Alignment.Center,
            ) {
                Text(label, color = if (chosen) colors.primary else colors.onBackground)
            }
        }
    }
}

@Composable
private fun DeviceRow(host: Host, note: String, busy: Host?, onClick: (Host) -> Unit) {
    val colors = MaterialTheme.colorScheme
    Row(
        Modifier.fillMaxWidth().clickable(enabled = busy == null) { onClick(host) }.padding(vertical = 16.dp),
        horizontalArrangement = Arrangement.spacedBy(16.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Dot(if (host.usb) colors.secondary else colors.primary)
        Column(Modifier.weight(1f)) {
            Text(if (host.usb) "USB 直连" else host.name, color = colors.onBackground, fontWeight = FontWeight.Medium)
            Metric(note, Modifier.padding(top = 4.dp))
        }
        Text(if (busy == host) "连接中…" else "连接  →", color = colors.primary)
    }
    HorizontalDivider(thickness = 0.5.dp)
}

@Composable
private fun PairDialog(host: Host, issue: String?, pair: (String?) -> Unit) {
    var code by remember(host) { mutableStateOf("") }
    AlertDialog(
        onDismissRequest = { pair(null) },
        shape = RectangleShape,
        title = { Text("配对 ${host.name}") },
        text = {
            Column {
                Text("请输入电脑上显示的 6 位配对码。请仅在可信网络使用无线连接。")
                OutlinedTextField(
                    value = code,
                    onValueChange = { code = it.filter { c -> c in '0'..'9' }.take(6) },
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.NumberPassword),
                    visualTransformation = PasswordVisualTransformation(),
                    singleLine = true,
                    shape = RectangleShape,
                    modifier = Modifier.padding(top = 16.dp),
                )
                if (issue != null) Text(issue, color = MaterialTheme.colorScheme.error)
            }
        },
        confirmButton = { Button({ pair(code) }, enabled = code.length == 6, shape = RectangleShape) { Text("配对") } },
        dismissButton = { TextButton({ pair(null) }) { Text("取消") } },
    )
}
