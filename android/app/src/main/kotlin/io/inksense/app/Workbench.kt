package io.inksense.app

import androidx.activity.compose.BackHandler
import androidx.compose.animation.animateContentSize
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.snap
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import io.inksense.design.Metric
import io.inksense.design.Setting
import io.inksense.protocol.Slot
import kotlinx.coroutines.delay

@Composable
fun Workbench(
    session: Session,
    stream: Stream,
    options: Options,
    update: (Options) -> Unit,
    leave: () -> Unit,
) {
    var drawing by remember { mutableStateOf(false) }
    var menu by remember { mutableStateOf(false) }
    var penOnly by remember { mutableStateOf(false) }
    BackHandler { menu = !menu }
    BoxWithConstraints(Modifier.fillMaxSize().background(Color.Black), contentAlignment = Alignment.Center) {
        val ratio = stream.width.toFloat() / stream.height
        AndroidView(
            factory = { CanvasView(it, session) { pressed -> drawing = pressed } },
            modifier = Modifier.aspectRatio(ratio),
            update = { it.options(if (penOnly) 2 else stream.profile.policy, options.cursor, options.predict) },
        )
        val widthPx = with(LocalDensity.current) { maxWidth.toPx() }
        val edge = if (options.right) Alignment.CenterEnd else Alignment.CenterStart
        Tools(
            Modifier.align(edge),
            session,
            stream,
            options,
            drawing,
            widthPx,
            { update(options.copy(right = it)) },
            { menu = true },
        )
    }
    if (menu) {
        val close = { menu = false }
        Dialog(onDismissRequest = close) {
            Column(
                Modifier.width(340.dp).background(MaterialTheme.colorScheme.surface)
                    .verticalScroll(rememberScrollState()).padding(24.dp),
            ) {
                Text(stream.profile.name, fontSize = 20.sp, color = MaterialTheme.colorScheme.onSurface)
                val link = if (session.host.usb) "USB" else "Wi-Fi"
                Metric(
                    "$link · ${stream.width}×${stream.height} · ${stream.fps} Hz · ${stream.rtt} ms",
                    Modifier.padding(vertical = 12.dp),
                )
                Setting("本地笔尖光标", options.cursor) { update(options.copy(cursor = it)) }
                Setting("淡色预测笔迹", options.predict) { update(options.copy(predict = it)) }
                Setting("仅允许笔输入", penOnly) { penOnly = it }
                Setting("快捷条靠右", options.right) { update(options.copy(right = it)) }
                Setting("静止高清补帧", stream.still) {
                    session.display(3, it)
                }
                Setting("独立扩展副屏", stream.extended) {
                    session.display(2, it)
                }
                if (stream.extended) {
                    Setting("竖屏", stream.height > stream.width) {
                        session.display(1, it)
                    }
                }
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
                    TextButton({
                        close()
                        leave()
                    }) {
                        Text("断开连接", color = MaterialTheme.colorScheme.error)
                    }
                    TextButton(close) { Text("返回画布") }
                }
            }
        }
    }
}

@Composable
private fun Tools(
    modifier: Modifier,
    session: Session,
    stream: Stream,
    options: Options,
    drawing: Boolean,
    widthPx: Float,
    move: (Boolean) -> Unit,
    menu: () -> Unit,
) {
    val colors = MaterialTheme.colorScheme
    var collapsed by remember { mutableStateOf(false) }
    var drag by remember { mutableFloatStateOf(0f) }
    val currentMove by rememberUpdatedState(move)
    val opacity by animateFloatAsState(
        if (drawing) 0.24f else 0.95f,
        if (options.reduceMotion) snap() else tween(150),
        label = "ink",
    )
    Column(
        modifier.alpha(opacity).padding(vertical = 16.dp).background(colors.surface)
            .border(0.5.dp, colors.outlineVariant)
            .animateContentSize(if (options.reduceMotion) snap() else spring())
            .width(if (collapsed) 18.dp else 86.dp),
        horizontalAlignment = Alignment.CenterHorizontally,
    ) {
        Box(
            Modifier.fillMaxWidth()
                .semantics { contentDescription = "轻触收起或展开，拖动换边，长按打开画布菜单" }
                .pointerInput(Unit) { detectTapGestures(onLongPress = { menu() }, onTap = { collapsed = !collapsed }) }
                .pointerInput(widthPx, options.right) {
                    detectDragGestures(
                        onDragStart = { drag = 0f },
                        onDragEnd = {
                            val inward = if (options.right) -drag else drag
                            if (inward > widthPx / 2) currentMove(!options.right)
                            collapsed = inward <= 0f
                        },
                    ) { change, amount ->
                        change.consume()
                        drag += amount.x
                    }
                }.padding(vertical = 16.dp),
            contentAlignment = Alignment.Center,
        ) {
            val size = if (collapsed) Modifier.size(4.dp, 36.dp) else Modifier.size(34.dp, 4.dp)
            Box(size.background(colors.primary, CircleShape))
        }
        if (!collapsed) {
            Column(Modifier.verticalScroll(rememberScrollState())) {
                Text(
                    stream.profile.name,
                    Modifier.fillMaxWidth().clickable(onClick = menu).padding(vertical = 10.dp),
                    textAlign = TextAlign.Center,
                    color = colors.primary,
                    fontSize = 11.sp,
                )
                stream.profile.slots.forEach { slot -> Shortcut(session, stream.profile.id, slot) }
                TextButton(menu, Modifier.fillMaxWidth()) { Text("画布") }
            }
        }
    }
}

@Composable
private fun Shortcut(session: Session, profile: Int, slot: Slot) {
    var pressed by remember(session, profile, slot) { mutableStateOf(false) }
    DisposableEffect(session, profile, slot) {
        onDispose { if (pressed) session.key(slot.id, 2) }
    }
    // Reaffirm a stationary hold before the host's 800 ms input watchdog fires.
    // The host treats DOWN on a held command as idempotent.
    LaunchedEffect(session, profile, slot, pressed) {
        while (pressed) {
            delay(350)
            if (pressed) session.key(slot.id, 1)
        }
    }
    val colors = MaterialTheme.colorScheme
    val action = if (slot.flags and 1 != 0) {
        Modifier.pointerInput(profile, slot, session) {
            detectTapGestures(
                onPress = {
                    pressed = true
                    session.key(slot.id, 1)
                    try {
                        tryAwaitRelease()
                    } finally {
                        session.key(slot.id, 2)
                        pressed = false
                    }
                },
            )
        }
    } else if (slot.flags and 2 != 0) {
        Modifier.clickable {
            pressed = !pressed
            session.key(slot.id, if (pressed) 1 else 2)
        }
    } else {
        Modifier.clickable { session.key(slot.id, 3) }
    }
    Text(
        slot.label,
        Modifier.fillMaxWidth().background(if (pressed) colors.primaryContainer else colors.surface)
            .then(action).padding(horizontal = 4.dp, vertical = 14.dp),
        textAlign = TextAlign.Center,
        fontSize = 14.sp,
        color = if (pressed) colors.primary else colors.onSurface,
    )
}
